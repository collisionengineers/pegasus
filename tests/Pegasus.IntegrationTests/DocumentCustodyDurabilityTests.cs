using Pegasus.Core.Custody;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Persistence.Migrations;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed partial class DocumentCustodyDurabilityTests
{
    [Fact]
    public async Task CaseDocumentsOriginalReportMarkIsDurableAndReplaySafe()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var firstOccurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "audit-report.pdf");
            var secondOccurrenceId = await SeedCurrentDocumentAsync(database, caseId, 1, "other-report.pdf");
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            MarkAsOriginalReportCommand command;
            OriginalReportRecorded recorded;

            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, 0, actor, $"original-report-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                command = new(
                    caseId,
                    lease.Version,
                    actor,
                    $"original-report:{Guid.NewGuid():N}",
                    lease.Token,
                    firstOccurrenceId,
                    await VersionIdAsync(database, firstOccurrenceId));
                var mark = scope.ServiceProvider.GetRequiredService<MarkAsOriginalReport>();

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    mark.ExecuteAsync(
                        command with
                        {
                            OperationKey = $"wrong-case-document:{Guid.NewGuid():N}",
                            DocumentOccurrenceId = Guid.NewGuid()
                        },
                        CancellationToken.None));

                recorded = await mark.ExecuteAsync(command, CancellationToken.None);
                var replay = await mark.ExecuteAsync(command, CancellationToken.None);

                Assert.Equal(recorded, replay);
            }

            await using (var verification = await database.CreateContextAsync())
            {
                var occurrences = await verification.Set<DocumentOccurrenceEntity>()
                    .OrderBy(value => value.Id)
                    .ToArrayAsync();
                Assert.Equal(
                    DocumentSemanticRole.AuditReport,
                    occurrences.Single(value => value.Id == firstOccurrenceId).SemanticRole);
                Assert.Equal(
                    DocumentSemanticRole.Instruction,
                    occurrences.Single(value => value.Id == secondOccurrenceId).SemanticRole);
                var history = await verification.CaseWorkflowEvents
                    .SingleAsync(value => value.EventType == "original_report_recorded");
                Assert.Equal("Original report: audit-report.pdf", history.Reason);
                Assert.Equal(command.OperationKey, history.OperationKey);
            }

            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, recorded.CaseVersion, actor, $"second-original-report-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                var second = command with
                {
                    ExpectedVersion = lease.Version,
                    OperationKey = $"second-original-report:{Guid.NewGuid():N}",
                    EditLeaseToken = lease.Token,
                    DocumentOccurrenceId = secondOccurrenceId,
                    DocumentVersionId = await VersionIdAsync(database, secondOccurrenceId)
                };

                var secondRecorded = await scope.ServiceProvider.GetRequiredService<MarkAsOriginalReport>()
                    .ExecuteAsync(second, CancellationToken.None);

                Assert.Equal(recorded.CaseVersion + 1, secondRecorded.CaseVersion);
                Assert.Equal(
                    DocumentSemanticRole.AuditReport, (await OccurrenceAsync(database, firstOccurrenceId)).SemanticRole);
                Assert.Equal(
                    DocumentSemanticRole.AuditReport, (await OccurrenceAsync(database, secondOccurrenceId)).SemanticRole);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// The marked document's own reading fills the Original report cells in
    /// the Mark's transaction (v28 P51, #840): a cell staff recorded keeps
    /// its value, as does one the Automation actor recorded on purpose
    /// (operator, 7 October 2026); one the extraction recorded takes the
    /// reading, every filled cell is recorded as the report extraction, the
    /// history keeps both values, and a replay writes nothing more.
    /// </summary>
    [Fact]
    public async Task MarkingFillsTheOriginalReportCellsStaffHaveNotRecorded()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "laird-report.pdf");
            var versionId = await VersionIdAsync(database, occurrenceId);
            var seededAt = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
            await using (var context = await database.CreateContextAsync())
            {
                context.CaseAssessmentFields.AddRange(
                    new CaseAssessmentFieldEntity
                    {
                        WorkId = caseId,
                        FieldPath = AssessmentVocabulary.OriginalReportAssessor,
                        Value = "Northside Assessors",
                        RecordedByKind = nameof(ActorKind.Staff),
                        RecordedBy = "staff-engineer",
                        RecordedAtUtc = seededAt
                    },
                    new CaseAssessmentFieldEntity
                    {
                        WorkId = caseId,
                        FieldPath = AssessmentVocabulary.OriginalReportRoadworthiness,
                        Value = "unroadworthy",
                        RecordedByKind = nameof(ActorKind.Automation),
                        RecordedBy = OriginalReportPrefillPolicy.RecorderId,
                        RecordedAtUtc = seededAt
                    },
                    new CaseAssessmentFieldEntity
                    {
                        WorkId = caseId,
                        FieldPath = AssessmentVocabulary.OriginalReportOutcome,
                        Value = "total_loss",
                        RecordedByKind = nameof(ActorKind.Automation),
                        RecordedBy = "pegasus-automation",
                        RecordedAtUtc = seededAt
                    });
                await context.SaveChangesAsync();
            }

            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var reading = new OriginalReportReading(
                new string('a', 64), "Laird Assessors", "2026-09-01", "roadworthy", "repairable", false);
            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, 0, actor, $"original-report-fill-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                var command = new MarkAsOriginalReportCommand(
                    caseId,
                    lease.Version,
                    actor,
                    $"original-report-fill:{Guid.NewGuid():N}",
                    lease.Token,
                    occurrenceId,
                    versionId);
                var store = scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>();

                await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkAsOriginalReportAsync(
                    command with
                    {
                        OperationKey = $"original-report-other-version:{Guid.NewGuid():N}",
                        DocumentVersionId = Guid.NewGuid()
                    },
                    Read(reading),
                    CancellationToken.None));

                var recorded = await store.MarkAsOriginalReportAsync(command, Read(reading), CancellationToken.None);
                var replay = await store.MarkAsOriginalReportAsync(
                    command, Read(reading with { Assessor = "Connexus Vehicle Assessors" }), CancellationToken.None);

                Assert.Equal(recorded, replay);
            }

            await using var verification = await database.CreateContextAsync();
            var cells = await verification.CaseAssessmentFields
                .Where(item => item.WorkId == caseId)
                .ToDictionaryAsync(item => item.FieldPath);
            Assert.Equal("Northside Assessors", cells[AssessmentVocabulary.OriginalReportAssessor].Value);
            Assert.Equal(nameof(ActorKind.Staff), cells[AssessmentVocabulary.OriginalReportAssessor].RecordedByKind);
            Assert.Equal("total_loss", cells[AssessmentVocabulary.OriginalReportOutcome].Value);
            Assert.Equal("pegasus-automation", cells[AssessmentVocabulary.OriginalReportOutcome].RecordedBy);
            foreach (var (path, value) in new[]
            {
                (AssessmentVocabulary.OriginalReportDate, "2026-09-01"),
                (AssessmentVocabulary.OriginalReportRoadworthiness, "roadworthy")
            })
            {
                Assert.Equal(value, cells[path].Value);
                Assert.Equal(nameof(ActorKind.Automation), cells[path].RecordedByKind);
                Assert.Equal(OriginalReportPrefillPolicy.RecorderId, cells[path].RecordedBy);
            }

            var history = await verification.ActionHistory
                .SingleAsync(item => item.EventKind == "original_report_recorded");
            Assert.Contains("\"original_report.roadworthiness\":\"unroadworthy\"", history.BeforeJson, StringComparison.Ordinal);
            Assert.Contains("\"original_report.roadworthiness\":\"roadworthy\"", history.AfterJson, StringComparison.Ordinal);
            Assert.DoesNotContain(AssessmentVocabulary.OriginalReportAssessor, history.AfterJson, StringComparison.Ordinal);
            Assert.DoesNotContain(AssessmentVocabulary.OriginalReportOutcome, history.AfterJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A fileless Principal API Audit keeps its declared verdict on the Case from
    /// creation (#919), which fills Repairable status then and again when the
    /// last marked report goes. Marking a report keeps it when the report
    /// printed no outcome or the same one, and blanks the cell when the report
    /// disagrees or its outcome cannot be read. What staff recorded stays.
    /// </summary>
    [Theory]
    [InlineData(null, false, false, "total_loss")]
    [InlineData("total_loss", false, false, "total_loss")]
    [InlineData("repairable", false, false, null)]
    [InlineData(null, true, false, null)]
    [InlineData("repairable", false, true, "total_loss")]
    public async Task MarkingAFilelessAuditsReportReconcilesItsDeclaredVerdict(
        string? printedOutcome, bool outcomeUnreadable, bool staffRecordedIt, string? expectedOutcome)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "laird-report.pdf");
            var versionId = await VersionIdAsync(database, occurrenceId);
            await using (var context = await database.CreateContextAsync())
            {
                // The declared verdict is on the Case and, as acceptance leaves it, in Outcome.
                (await context.Cases.SingleAsync(item => item.Id == caseId)).StandaloneAuditAssessment = "total_loss";
                context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
                {
                    WorkId = caseId,
                    FieldPath = AssessmentVocabulary.OriginalReportOutcome,
                    Value = "total_loss",
                    RecordedByKind = staffRecordedIt ? nameof(ActorKind.Staff) : nameof(ActorKind.Automation),
                    RecordedBy = staffRecordedIt ? "staff-engineer" : OriginalReportPrefillPolicy.RecorderId,
                    RecordedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)
                });
                await context.SaveChangesAsync();
            }

            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var reading = new OriginalReportReading(
                new string('a', 64), "Laird Assessors", "2026-09-01", "roadworthy", printedOutcome, outcomeUnreadable);
            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, 0, actor, $"fileless-mark-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>()
                    .MarkAsOriginalReportAsync(
                        new MarkAsOriginalReportCommand(
                            caseId,
                            lease.Version,
                            actor,
                            $"fileless-mark:{Guid.NewGuid():N}",
                            lease.Token,
                            occurrenceId,
                            versionId),
                        Read(reading),
                        CancellationToken.None);
            }

            await using var verification = await database.CreateContextAsync();
            var cells = await verification.CaseAssessmentFields
                .Where(item => item.WorkId == caseId)
                .ToDictionaryAsync(item => item.FieldPath);
            Assert.Equal(
                expectedOutcome,
                cells.TryGetValue(AssessmentVocabulary.OriginalReportOutcome, out var outcome) ? outcome.Value : null);
            Assert.Equal("Laird Assessors", cells[AssessmentVocabulary.OriginalReportAssessor].Value);
            Assert.Equal("roadworthy", cells[AssessmentVocabulary.OriginalReportRoadworthiness].Value);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A reading of bytes other than the marked version's fills nothing: the
    /// role is still recorded and the cells stay hand-entered.
    /// </summary>
    [Fact]
    public async Task AReadingOfOtherBytesFillsNoOriginalReportCell()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "other-report.pdf");
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, 0, actor, $"original-report-mismatch-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>()
                    .MarkAsOriginalReportAsync(
                        new(
                            caseId,
                            lease.Version,
                            actor,
                            $"original-report-mismatch:{Guid.NewGuid():N}",
                            lease.Token,
                            occurrenceId,
                            await VersionIdAsync(database, occurrenceId)),
                        Read(new(new string('b', 64), "Laird Assessors", "2026-09-01", "roadworthy", "repairable", false)),
                        CancellationToken.None);
            }

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                DocumentSemanticRole.AuditReport,
                (await verification.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId))
                    .SemanticRole);
            Assert.False(await verification.CaseAssessmentFields.AnyAsync(item => item.WorkId == caseId));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A report recognised among a receipt's filed files is recorded by the
    /// system exactly as a staff Mark records one (#901): the Audit report
    /// role, the Original report cells staff have not recorded, the history
    /// line in the system's name, and a replay that writes nothing more. Once
    /// recorded, the Case no longer awaits its report.
    /// </summary>
    [Fact]
    public async Task ARecognisedReportIsRecordedByTheSystemAsAStaffMarkRecordsOne()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var receiptId = Guid.NewGuid();
            var assetId = Guid.NewGuid();
            var occurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 0, "connexus-report.pdf",
                AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId),
                DocumentSemanticRole.Correspondence,
                source: DocumentSource.Intake);
            await SeedCurrentDocumentAsync(
                database, caseId, 1, "other-case-file.pdf", role: DocumentSemanticRole.Correspondence,
                sha256: new string('b', 64));
            await using (var context = await database.CreateContextAsync())
            {
                context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
                {
                    WorkId = caseId,
                    FieldPath = AssessmentVocabulary.OriginalReportAssessor,
                    Value = "Northside Assessors",
                    RecordedByKind = nameof(ActorKind.Staff),
                    RecordedBy = "staff-engineer",
                    RecordedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)
                });
                await context.SaveChangesAsync();
            }

            var reading = new OriginalReportReading(
                new string('a', 64), "Connexus Vehicle Assessors", "2026-03-09", "unroadworthy", "repairable", false);
            await using (var scope = database.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IRecogniseOriginalReportStore>();
                // Found by the bytes' hash, however the file was filed, and whatever
                // case the hash was recorded in: mail intake writes capitals.
                var found = await store.FindAwaitingCandidatesAsync(
                    caseId,
                    receiptId,
                    [new(assetId, new string('A', 64)), new(Guid.NewGuid(), new string('c', 64))],
                    CancellationToken.None);
                Assert.True(found.CaseAwaitsReport);
                var candidate = Assert.Single(found.Filed);
                Assert.Equal(new(assetId, occurrenceId, await VersionIdAsync(database, occurrenceId)), candidate);
                var command = new RecordRecognisedOriginalReport(
                    caseId,
                    receiptId,
                    candidate.DocumentOccurrenceId,
                    candidate.DocumentVersionId,
                    ActionActor.SystemWorker("intake-processing"),
                    OriginalReportRecognitionOperationKey.For(receiptId));

                var recorded = await store.RecordRecognisedAsync(command, Read(reading), CancellationToken.None);
                var replay = await store.RecordRecognisedAsync(command, Read(reading), CancellationToken.None);

                Assert.NotNull(recorded);
                Assert.Equal(recorded, replay);
                Assert.Equal(1, recorded.CaseVersion);
                var afterwards = await store.FindAwaitingCandidatesAsync(
                    caseId, receiptId, [new(assetId, new string('a', 64))], CancellationToken.None);
                Assert.False(afterwards.CaseAwaitsReport);
                Assert.Empty(afterwards.Filed);
            }

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                DocumentSemanticRole.AuditReport,
                (await verification.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId))
                    .SemanticRole);
            var cells = await verification.CaseAssessmentFields
                .Where(item => item.WorkId == caseId)
                .ToDictionaryAsync(item => item.FieldPath);
            Assert.Equal("Northside Assessors", cells[AssessmentVocabulary.OriginalReportAssessor].Value);
            Assert.Equal("2026-03-09", cells[AssessmentVocabulary.OriginalReportDate].Value);
            Assert.Equal(OriginalReportPrefillPolicy.RecorderId, cells[AssessmentVocabulary.OriginalReportDate].RecordedBy);
            var history = await verification.CaseWorkflowEvents
                .SingleAsync(value => value.EventType == "original_report_recorded");
            Assert.Equal("Original report: connexus-report.pdf", history.Reason);
            Assert.Equal(nameof(ActorKind.SystemWorker), history.ActorKind);
            Assert.Equal(OriginalReportRecognitionOperationKey.For(receiptId), history.OperationKey);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Recognition yields to a member of staff editing the Case and writes
    /// nothing, so its retry records the report once they finish; a Case that
    /// is not an open Audit awaiting its report records nothing at all.
    /// </summary>
    [Fact]
    public async Task RecognitionYieldsToACaseEditorAndRecordsNothingOnACaseNoLongerAwaitingItsReport()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var receiptId = Guid.NewGuid();
            var assetId = Guid.NewGuid();
            var report = await SeedCurrentDocumentAsync(
                database, caseId, 0, "report.pdf",
                AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId),
                DocumentSemanticRole.Correspondence,
                source: DocumentSource.Intake);
            var command = new RecordRecognisedOriginalReport(
                caseId, receiptId, report, await VersionIdAsync(database, report),
                ActionActor.SystemWorker("intake-processing"), OriginalReportRecognitionOperationKey.For(receiptId));
            var reading = new OriginalReportReading(
                new string('a', 64), "Connexus Vehicle Assessors", "2026-03-09", "unroadworthy", "repairable", false);
            await using var scope = database.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IRecogniseOriginalReportStore>();

            await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, 0, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]),
                    $"recognition-editor:{Guid.NewGuid():N}"),
                CancellationToken.None);
            await Assert.ThrowsAsync<IntakeDependencyUnavailableException>(
                () => store.RecordRecognisedAsync(command, Read(reading), CancellationToken.None));

            // The editor finished and the Case was closed: it no longer awaits its report.
            await using (var context = await database.CreateContextAsync())
            {
                var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
                workflow.State = nameof(CaseLifecycleState.PrincipalCancelled);
                workflow.EditLeaseExpiresAtUtc = null;
                await context.SaveChangesAsync();
            }

            var completed = await store.FindAwaitingCandidatesAsync(
                caseId, receiptId, [new(assetId, new string('a', 64))], CancellationToken.None);
            Assert.False(completed.CaseAwaitsReport);
            Assert.Empty(completed.Filed);
            Assert.Null(await store.RecordRecognisedAsync(command, Read(reading), CancellationToken.None));

            await using var verification = await database.CreateContextAsync();
            Assert.False(await verification.Set<DocumentOccurrenceEntity>()
                .AnyAsync(item => item.SemanticRole == DocumentSemanticRole.AuditReport));
            Assert.False(await verification.CaseWorkflowEvents
                .AnyAsync(value => value.EventType == "original_report_recorded"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A recognition that lands behind an editor whose lease lapsed fills the
    /// empty mileage from the report and puts its date in place of the
    /// Inspection date, staling the generated report that printed the old one.
    /// Their save, prepared before the fill, posts the mileage box empty and
    /// the old date as the page showed them: neither is staff's answer, so the
    /// fills stand (docs/product/case-workspace.md, system work keeps the session).
    /// </summary>
    [Fact]
    public async Task ASaveBehindAnOriginalReportFillKeepsTheFill()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            await using (var context = await database.CreateContextAsync())
            {
                context.CaseDataFields.Add(new()
                {
                    WorkId = caseId,
                    FieldName = CaseDataFieldNames.InspectionDate,
                    ValueKind = CaseDataCodes.Fact,
                    ValueType = CaseDataCodes.Date,
                    Value = "2026-03-01",
                    SourceKind = CaseDataCodes.IntakeEvidence,
                    SourceIdentity = "instruction-fixture",
                    SourceLabel = "instructions.pdf",
                    PolicyKey = "qdos_instruction",
                    PolicyVersion = 1
                });
                await context.SaveChangesAsync();
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);
            var receiptId = Guid.NewGuid();
            var assetId = Guid.NewGuid();
            var report = await SeedCurrentDocumentAsync(
                database, caseId, 0, "connexus-report.pdf",
                AutomaticCaseEvidencePromotionOperationKey.For(caseId, receiptId, assetId),
                DocumentSemanticRole.Correspondence,
                source: DocumentSource.Intake);
            var versionId = await VersionIdAsync(database, report);
            var editor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            await using var scope = database.CreateAsyncScope();
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, 0, editor, $"report-fill-behind-lease:{Guid.NewGuid():N}"),
                CancellationToken.None);
            // The editor's lease lapses with nobody claiming the Case, so the
            // recognition no longer yields and their save still lands.
            await using (var context = await database.CreateContextAsync())
            {
                var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
                workflow.EditLeaseExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
                await context.SaveChangesAsync();
            }

            var recorded = await scope.ServiceProvider.GetRequiredService<IRecogniseOriginalReportStore>()
                .RecordRecognisedAsync(
                    new RecordRecognisedOriginalReport(
                        caseId, receiptId, report, versionId,
                        ActionActor.SystemWorker("intake-processing"),
                        OriginalReportRecognitionOperationKey.For(receiptId)),
                    Read(new(
                        new string('a', 64), "Connexus Vehicle Assessors", "2026-03-09", null, null, false, 28136, "miles")),
                    CancellationToken.None);
            Assert.NotNull(recorded);
            Assert.True(recorded.CaseVersion > lease.Version);

            var saved = await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(
                    caseId, lease.Version, editor, $"report-fill-behind-save:{Guid.NewGuid():N}", null, lease.Token)
                {
                    Vehicle = new("AB12CDE", "Ford", "Focus", null, null),
                    Inspection = new(
                        null, null, null, null, new DateOnly(2026, 3, 1), null, null, null, null, null, null)
                },
                CancellationToken.None);

            Assert.Equal(new DateOnly(2026, 3, 9), saved.Data.Inspection.InspectionDate.Fact?.Value);
            Assert.False(saved.Data.Vehicle.Mileage.Cleared);
            Assert.Equal(28136L, saved.Data.Vehicle.Mileage.Fact?.Value);
            await using var verification = await database.CreateContextAsync();
            Assert.False(await verification.CaseDataFields.AnyAsync(item =>
                item.WorkId == caseId && item.ValueKind == CaseDataCodes.Confirmed));
            Assert.Equal(versionId.ToString("D"), (await verification.CaseDataFields.SingleAsync(item =>
                item.WorkId == caseId
                && item.FieldName == CaseDataFieldNames.VehicleMileage
                && item.ValueKind == CaseDataCodes.Fact)).SourceIdentity);
            Assert.Equal(
                nameof(CaseReportGenerationState.Stale),
                await verification.Set<CaseReportGenerationEntity>()
                    .Where(item => item.Id == generationId)
                    .Select(item => item.State)
                    .SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A Not ready Audit waiting only for its mileage moves to Review by itself
    /// when the report marked as its original states one: the mileage
    /// fills the empty Case mileage, sourced to the report, and the history
    /// lists it beside the cells.
    /// </summary>
    [Fact]
    public async Task MarkingAReportThatStatesAMileageMovesAMileageOnlyAuditToReview()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
            var versionId = await VersionIdAsync(database, occurrenceId);

            await MarkWithMileageAsync(database, caseId, occurrenceId, versionId);

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                nameof(CaseLifecycleState.Review),
                (await verification.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
            var fields = await verification.CaseDataFields
                .Where(item => item.WorkId == caseId)
                .ToDictionaryAsync(item => item.FieldName);
            var mileage = fields[CaseDataFieldNames.VehicleMileage];
            Assert.Equal("28136", mileage.Value);
            Assert.Equal(CaseDataCodes.Fact, mileage.ValueKind);
            Assert.Equal(CaseDataCodes.IntakeEvidence, mileage.SourceKind);
            Assert.Equal(versionId.ToString("D"), mileage.SourceIdentity);
            Assert.Equal("connexus-report.pdf", mileage.SourceLabel);
            Assert.Equal("miles", fields[CaseDataFieldNames.VehicleMileageUnit].Value);
            // The report's date is the Audit's Inspection date.
            var inspected = fields[CaseDataFieldNames.InspectionDate];
            Assert.Equal("2026-03-09", inspected.Value);
            Assert.Equal(OriginalReportPrefillPolicy.InspectionDatePolicyKey, inspected.PolicyKey);
            var history = await verification.ActionHistory
                .SingleAsync(item => item.EventKind == "original_report_recorded");
            Assert.Contains("\"vehicle_mileage\":null", history.BeforeJson, StringComparison.Ordinal);
            Assert.Contains("\"vehicle_mileage\":\"28136\"", history.AfterJson, StringComparison.Ordinal);
            Assert.Contains("\"inspection_date\":\"2026-03-09\"", history.AfterJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A mileage the Case already holds is never replaced by the report's,
    /// and a fill that does not happen re-checks nothing.
    /// </summary>
    [Fact]
    public async Task AReportsMileageNeverReplacesTheCasesOwn()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: 41200);
            var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");

            await MarkWithMileageAsync(database, caseId, occurrenceId, await VersionIdAsync(database, occurrenceId));

            await using var verification = await database.CreateContextAsync();
            var mileage = Assert.Single(await verification.CaseDataFields
                .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                .ToListAsync());
            Assert.Equal("41200", mileage.Value);
            Assert.Equal("instruction-fixture", mileage.SourceIdentity);
            Assert.Equal(
                nameof(CaseLifecycleState.NotReady),
                (await verification.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A recognised garage estimate mailed to the Case is typed by its header:
    /// its Correspondence file becomes an External estimate, the
    /// Case's empty mileage and VIN are filled from it, one history
    /// line says "Estimate read: <file>" and the VIN its own line,
    /// and a mileage-only Not ready Case moves to Review.
    /// Read again, it records nothing more.
    /// </summary>
    [Fact]
    public async Task WorkerCanCheckFiledEstimateAgainstRetainedLookupHistory()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var occurrenceId = await SeedCurrentDocumentAsync(database, caseId, 0, "worker-estimate.pdf",
            role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
        var candidate = await EstimateCandidateAsync(database, occurrenceId);
        var workId = Guid.NewGuid();
        var observationId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 8, 22, 18, 47, 0, TimeSpan.Zero);
        const string history = """{"version":1,"observations":[{"testDate":"2026-08-01","testStatus":"PASSED","mileage":20000,"mileageUnit":"miles"}]}""";
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO ExternalWorkItems (Id, CaseId, Kind, OperationKey, State, AttemptCount, DueAtUtc) VALUES ({workId}, {caseId}, {ExternalWorkKinds.VehicleLookup}, {"worker-estimate-lookup"}, {"pending"}, {0}, {now})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO VehicleLookupRequests (WorkItemId, CaseId, Registration, OperationKey, RequestFingerprint, RequestedByKind, RequestedBySubjectId, RequestedByRolesJson, RequestedAtUtc, ResultingCaseVersion) VALUES ({workId}, {caseId}, {"AB12CDE"}, {"worker-estimate-lookup"}, {new string('0', 64)}, {"SystemWorker"}, {"test"}, {"[]"}, {now}, {0L})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO VehicleLookupObservations (Id, WorkItemId, AttemptNumber, Outcome, Registration, Provider, ProviderVersion, ResponseIdentity, RetrievedAtUtc, MotTestsJson, RecordedAtUtc) VALUES ({observationId}, {workId}, {1}, {"current"}, {"AB12CDE"}, {"fixture"}, {"1"}, {"worker-estimate-response"}, {now}, {history}, {now})");
        }
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_estimate_worker] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_estimate_worker];
            """);
        await database.AsDatabaseUserAsync("pegasus_test_estimate_worker", async connection =>
        {
            var store = new EfEstimateRecognitionCandidates(new ConnectedContextFactory(connection), TimeProvider.System);
            await store.RecordReadingAsync(candidate,
                new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 24534, "miles"), default);
        });
        await using var after = await database.CreateContextAsync();
        var document = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == candidate.VersionId.ToString("D"));
        var latest = await after.WorkMileageDecisions.Where(item => item.CandidateId == document.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal(observationId, latest.ObservationId);
    }

    [Fact]
    public async Task ARecognisedEstimateTypesItsMailedFileAndFillsTheCasesEmptyMileageAndVin()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var occurrenceId = await SeedCurrentDocumentAsync(
            database, caseId, 0, "garage-estimate.pdf",
            role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
        var candidate = await EstimateCandidateAsync(database, occurrenceId);
        var reading = new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, "WVWZZZ1KZAW000001", 24534, "miles");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RecordReadingAsync(
            database, candidate, reading with { HeaderType = DocumentSemanticRole.EngineerReport }));
        await RecordReadingAsync(database, candidate, reading);
        await RecordReadingAsync(database, candidate, reading);

        await using var verification = await database.CreateContextAsync();
        var occurrence = await verification.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId);
        Assert.Equal(DocumentSemanticRole.ExternalEstimate, occurrence.SemanticRole);
        var mileage = await verification.CaseDataFields
            .SingleAsync(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage);
        Assert.Equal("24534", mileage.Value);
        Assert.Equal(CaseDataCodes.Fact, mileage.ValueKind);
        Assert.Equal(FiledEstimateReading.MileagePolicyKey, mileage.PolicyKey);
        Assert.Equal(candidate.VersionId.ToString("D"), mileage.SourceIdentity);
        Assert.Equal("garage-estimate.pdf", mileage.SourceLabel);
        Assert.Equal(
            "WVWZZZ1KZAW000001",
            await verification.CaseAssessmentFields
                .Where(item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.VehicleVin)
                .Select(item => item.Value)
                .SingleAsync());
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            (await verification.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
        var read = await verification.CaseWorkflowEvents
            .SingleAsync(item => item.CaseId == caseId && item.EventType == "estimate_read");
        Assert.Equal("Estimate read: garage-estimate.pdf", read.Reason);
        Assert.Equal(nameof(ActorKind.SystemWorker), read.ActorKind);
        Assert.Contains("vehicle_mileage", read.ResultJson, StringComparison.Ordinal);
        var history = await verification.ActionHistory.SingleAsync(item => item.EventKind == "estimate_read");
        Assert.Contains("\"SemanticRole\":\"Correspondence\"", history.BeforeJson, StringComparison.Ordinal);
        Assert.Contains("\"SemanticRole\":\"ExternalEstimate\"", history.AfterJson, StringComparison.Ordinal);
        var vin = await verification.CaseWorkflowEvents
            .SingleAsync(item => item.CaseId == caseId && item.EventType == "glass_vin_filled");
        Assert.Equal("The estimate's VIN filled the Case's empty VIN.", vin.Reason);
    }

    /// <summary>
    /// Our own estimate never replaces the mileage the Case has (operator,
    /// 17 December 2026): its figure is kept as our own estimate's, held, and
    /// the Case keeps its mileage, its source and a current report.
    /// </summary>
    [Fact]
    public async Task OurOwnEstimateKeepsTheCasesMileageAndItsReportCurrent()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: 41200);
        var generationId = await SeedCurrentGenerationAsync(database, caseId);
        var occurrenceId = await SeedCurrentDocumentAsync(
            database, caseId, 0, "ce-estimate.pdf",
            role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
        var candidate = await EstimateCandidateAsync(database, occurrenceId);

        await RecordReadingAsync(database, candidate,
            new FiledEstimateReading(DocumentSemanticRole.CeEstimate, null, 36194, "miles"));

        await using var verification = await database.CreateContextAsync();
        Assert.Equal(DocumentSemanticRole.CeEstimate, (await OccurrenceAsync(database, occurrenceId)).SemanticRole);
        var mileage = await verification.CaseDataFields
            .SingleAsync(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage);
        Assert.Equal("41200", mileage.Value);
        Assert.Equal("instruction-fixture", mileage.SourceIdentity);
        Assert.Equal("qdos_instruction", mileage.PolicyKey);
        var own = await verification.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == candidate.VersionId.ToString("D"));
        Assert.Equal(nameof(MileageCandidateSource.OwnEstimate), own.SourceKind);
        Assert.Equal(CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey, own.PolicyKey);
        var decision = await verification.WorkMileageDecisions.Where(item => item.CandidateId == own.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("Held", decision.Decision);
        Assert.Equal(nameof(MileageDecisionReason.LowerRank), decision.DecisionReason);
        Assert.Equal("Confirmed", await verification.Set<CaseReportGenerationEntity>()
            .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
    }

    /// <summary>
    /// On a Case with no mileage our own estimate's figure fills it, and the
    /// report prints the online data sentence.
    /// </summary>
    [Fact]
    public async Task OurOwnEstimateFillsAnEmptyMileageWithTheOnlineDataSentence()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var occurrenceId = await SeedCurrentDocumentAsync(
            database, caseId, 0, "ce-estimate.pdf",
            role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
        var candidate = await EstimateCandidateAsync(database, occurrenceId);

        await RecordReadingAsync(database, candidate,
            new FiledEstimateReading(DocumentSemanticRole.CeEstimate, null, 36194, "miles"));

        await using var verification = await database.CreateContextAsync();
        var fields = await verification.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        var mileage = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.VehicleMileage);
        Assert.Equal("36194", mileage.Value);
        Assert.Equal(candidate.VersionId.ToString("D"), mileage.SourceIdentity);
        Assert.Equal(CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey, mileage.PolicyKey);
        Assert.Equal(
            CaseVehicleMileageSourcePolicy.OnlineData,
            EfVehicleLookupWorkStore.ReportVehicleDependencies(fields).MileageSource);
    }

    /// <summary>
    /// A file read as an outside estimate replaces the lookup's figure as
    /// before. Typed later as one of our own estimates, its figure becomes our
    /// own estimate's: the lookup's figure comes back with its source, and the
    /// report the change puts out of date is marked so.
    /// </summary>
    [Fact]
    public async Task AnEstimateTypedOursLaterGivesTheCaseItsEarlierMileageBack()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var observationKey = await SeedLookupMileageAsync(database, caseId);
            var occurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 0, "estimate.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var candidate = await EstimateCandidateAsync(database, occurrenceId);
            await RecordReadingAsync(database, candidate,
                new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 36194, "miles"));
            await using (var read = await database.CreateContextAsync())
            {
                Assert.Equal("36194", await read.CaseDataFields
                    .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                    .Select(item => item.Value).SingleAsync());
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                new SetDocumentTypeCommand(
                    caseId, occurrenceId, candidate.VersionId, DocumentSemanticRole.CeEstimate, actor,
                    "This is our own estimate.", $"document-type:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var fields = await verification.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            var mileage = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.VehicleMileage);
            Assert.Equal("30000", mileage.Value);
            Assert.Equal(CaseDataCodes.VehicleLookup, mileage.SourceKind);
            Assert.Equal(observationKey, mileage.SourceIdentity);
            Assert.Equal(
                CaseVehicleMileageSourcePolicy.OnlineData,
                EfVehicleLookupWorkStore.ReportVehicleDependencies(fields).MileageSource);
            var own = await verification.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
                && item.SourceIdentity == candidate.VersionId.ToString("D"));
            Assert.Equal(nameof(MileageCandidateSource.OwnEstimate), own.SourceKind);
            Assert.Equal(WorkMileagePolicy.GetRank(MileageCandidateSource.OwnEstimate), own.Rank);
            Assert.Equal(nameof(CaseReportGenerationState.Stale), await verification.Set<CaseReportGenerationEntity>()
                .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Our own estimate A fills the empty mileage; estimate B, read as an
    /// outside firm's, replaces it; B typed later as ours gives the Case A's
    /// figure and source back, the figure that stood before B. Both files
    /// were filed in one batch, at the same time.
    /// </summary>
    [Fact]
    public async Task AnEstimateTypedOursLaterGivesBackOurEarlierEstimatesFigure()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            var ours = await SeedCurrentDocumentAsync(
                database, caseId, 0, "ce-estimate.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var later = await SeedCurrentDocumentAsync(
                database, caseId, 1, "estimate.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var filedAt = DateTimeOffset.UtcNow.AddHours(-1);
            await using (var seed = await database.CreateContextAsync())
            {
                foreach (var occurrence in await seed.Set<DocumentOccurrenceEntity>()
                             .Where(item => item.Id == ours || item.Id == later).ToListAsync())
                {
                    (await seed.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == occurrence.VersionId))
                        .CreatedAtUtc = filedAt;
                }
                await seed.SaveChangesAsync();
            }
            var oursCandidate = await EstimateCandidateAsync(database, ours);
            var laterCandidate = await EstimateCandidateAsync(database, later);
            await RecordReadingAsync(database, oursCandidate,
                new FiledEstimateReading(DocumentSemanticRole.CeEstimate, null, 24000, "miles"));
            await RecordReadingAsync(database, laterCandidate,
                new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 36194, "miles"));
            await using (var read = await database.CreateContextAsync())
            {
                Assert.Equal("36194", await read.CaseDataFields
                    .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                    .Select(item => item.Value).SingleAsync());
            }

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                new SetDocumentTypeCommand(
                    caseId, later, laterCandidate.VersionId, DocumentSemanticRole.CeEstimate, actor,
                    "This is our own estimate too.", $"document-type:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var fields = await verification.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            var mileage = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.VehicleMileage);
            Assert.Equal("24000", mileage.Value);
            Assert.Equal(oursCandidate.VersionId.ToString("D"), mileage.SourceIdentity);
            Assert.Equal("ce-estimate.pdf", mileage.SourceLabel);
            Assert.Equal(CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey, mileage.PolicyKey);
            Assert.Equal(
                CaseVehicleMileageSourcePolicy.OnlineData,
                EfVehicleLookupWorkStore.ReportVehicleDependencies(fields).MileageSource);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CorrectingOneOfTwoConflictingEstimatesSuppliesTheLastMissingMileage()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            // The Case still needs images when the first reading arrives.
            await using (var seed = await database.CreateContextAsync())
            {
                await seed.Cases.Where(item => item.Id == caseId).ExecuteUpdateAsync(
                    updates => updates.SetProperty(item => item.ImagesComplete, false));
            }
            var outside = await SeedCurrentDocumentAsync(database, caseId, 0, "outside.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var ours = await SeedCurrentDocumentAsync(database, caseId, 1, "ours.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var candidate = await EstimateCandidateAsync(database, ours);
            await RecordReadingAsync(database, await EstimateCandidateAsync(database, outside),
                new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 24000, "miles"));
            await RecordReadingAsync(database, candidate,
                new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 96194, "miles"));
            await using (var read = await database.CreateContextAsync())
            {
                var fields = await read.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
                Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
                await read.Cases.Where(item => item.Id == caseId).ExecuteUpdateAsync(
                    updates => updates.SetProperty(item => item.ImagesComplete, true));
                Assert.Equal(nameof(CaseLifecycleState.NotReady),
                    (await read.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
            }

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                new SetDocumentTypeCommand(caseId, ours, candidate.VersionId, DocumentSemanticRole.CeEstimate, actor,
                    "This is our own estimate.", $"document-type:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var after = await verification.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal("24000", CaseDataFieldValues.Accepted(after, CaseDataFieldNames.VehicleMileage));
            Assert.Equal(nameof(CaseLifecycleState.Review),
                (await verification.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Our own estimate, typed later as an outside firm's estimate, is one:
    /// its figure moves to the documents rung and replaces the lookup's, as
    /// an outside estimate's does, and the report it puts out of date is
    /// marked so (the lead's reading of the operator's answer). A type that
    /// is not an estimate on the way leaves the figure where it is and does
    /// not change the outcome.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OurOwnEstimateTypedAnOutsideEstimateLaterTakesTheDocumentsRung(bool throughOther)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedLookupMileageAsync(database, caseId);
            var occurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 0, "estimate.pdf",
                role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
            var candidate = await EstimateCandidateAsync(database, occurrenceId);
            await RecordReadingAsync(database, candidate,
                new FiledEstimateReading(DocumentSemanticRole.CeEstimate, null, 36194, "miles"));
            await using (var read = await database.CreateContextAsync())
            {
                Assert.Equal("30000", await read.CaseDataFields
                    .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                    .Select(item => item.Value).SingleAsync());
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var setType = scope.ServiceProvider.GetRequiredService<ISetDocumentType>();
            if (throughOther)
            {
                var otherLease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
                await setType.ExecuteAsync(
                    new SetDocumentTypeCommand(
                        caseId, occurrenceId, candidate.VersionId, DocumentSemanticRole.Other, actor,
                        "Not sure whose estimate this is.", $"document-type:{Guid.NewGuid():N}",
                        otherLease.Version, otherLease.Token),
                    CancellationToken.None);
                await using var between = await database.CreateContextAsync();
                Assert.Equal("30000", await between.CaseDataFields
                    .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                    .Select(item => item.Value).SingleAsync());
                Assert.Equal(nameof(MileageCandidateSource.OwnEstimate), await between.WorkMileageCandidates
                    .Where(item => item.WorkId == caseId && item.SourceIdentity == candidate.VersionId.ToString("D"))
                    .Select(item => item.SourceKind).SingleAsync());
            }
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await setType.ExecuteAsync(
                new SetDocumentTypeCommand(
                    caseId, occurrenceId, candidate.VersionId, DocumentSemanticRole.ExternalEstimate, actor,
                    "This is the repairer's estimate.", $"document-type:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var fields = await verification.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            var mileage = Assert.Single(fields, item => item.FieldName == CaseDataFieldNames.VehicleMileage);
            Assert.Equal("36194", mileage.Value);
            Assert.Equal(candidate.VersionId.ToString("D"), mileage.SourceIdentity);
            Assert.Equal(FiledEstimateReading.MileagePolicyKey, mileage.PolicyKey);
            Assert.Equal(
                CaseVehicleMileageSourcePolicy.Principal,
                EfVehicleLookupWorkStore.ReportVehicleDependencies(fields).MileageSource);
            var document = await verification.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
                && item.SourceIdentity == candidate.VersionId.ToString("D"));
            Assert.Equal(nameof(MileageCandidateSource.Document), document.SourceKind);
            Assert.Equal(WorkMileagePolicy.GetRank(MileageCandidateSource.Document), document.Rank);
            Assert.Equal(nameof(CaseReportGenerationState.Stale), await verification.Set<CaseReportGenerationEntity>()
                .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// The Case's instruction complete with the lookup's MOT estimate of
    /// 30,000 miles standing as its mileage; returns the observation key the
    /// figure names.
    /// </summary>
    private static async Task<string> SeedLookupMileageAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: 30000);
        var observationKey = Guid.NewGuid().ToString("D");
        var lookupAt = DateTimeOffset.UtcNow.AddDays(-2);
        await using (var seed = await database.CreateContextAsync())
        {
            foreach (var field in await seed.CaseDataFields.Where(item => item.WorkId == caseId
                         && (item.FieldName == CaseDataFieldNames.VehicleMileage
                             || item.FieldName == CaseDataFieldNames.VehicleMileageUnit)).ToListAsync())
            {
                field.SourceKind = CaseDataCodes.VehicleLookup;
                field.SourceIdentity = observationKey;
                field.SourceLabel = "DVSA";
                field.PolicyKey = "mot-estimate-fixture";
            }
            var lookupCandidate = new WorkMileageCandidateEntity
            {
                Id = Guid.NewGuid(), WorkId = caseId, SourceKind = nameof(MileageCandidateSource.MotEstimate),
                Rank = WorkMileagePolicy.GetRank(MileageCandidateSource.MotEstimate), SourceIdentity = observationKey,
                DataSourceKind = CaseDataCodes.VehicleLookup, DataSourceLabel = "DVSA", Occurrence = "mot-estimate-fixture",
                Value = 30000, Unit = "Miles", ObservedAtUtc = lookupAt, Qualifier = "Reading", Registration = "AB12CDE",
                PolicyKey = "mot-estimate-fixture", PolicyVersion = 1
            };
            seed.WorkMileageCandidates.Add(lookupCandidate);
            seed.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(), CandidateId = lookupCandidate.Id, Sequence = 1,
                CheckOutcome = "NotCheckedYet", Decision = "Standing", DecidedAtUtc = lookupAt
            });
            await seed.SaveChangesAsync();
        }
        return observationKey;
    }

    [Fact]
    public async Task ADocumentMileageFillWithOnlyDifferentUnitSpellingKeepsTheReportCurrent()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: 24534);
        const string earlierSourceIdentity = "earlier-estimate-version";
        var earlierObservedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await using (var seed = await database.CreateContextAsync())
        {
            var mileage = await seed.CaseDataFields.SingleAsync(item => item.WorkId == caseId
                && item.FieldName == CaseDataFieldNames.VehicleMileage);
            var unit = await seed.CaseDataFields.SingleAsync(item => item.WorkId == caseId
                && item.FieldName == CaseDataFieldNames.VehicleMileageUnit);
            mileage.SourceIdentity = earlierSourceIdentity;
            mileage.SourceLabel = "earlier-estimate.pdf";
            mileage.PolicyKey = FiledEstimateReading.MileagePolicyKey;
            mileage.PolicyVersion = FiledEstimateReading.MileagePolicyVersion;
            unit.SourceIdentity = earlierSourceIdentity;
            unit.SourceLabel = "earlier-estimate.pdf";
            unit.PolicyKey = FiledEstimateReading.MileagePolicyKey;
            unit.PolicyVersion = FiledEstimateReading.MileagePolicyVersion;
            unit.Value = "Miles";
            var existingCandidate = new WorkMileageCandidateEntity
            {
                Id = Guid.NewGuid(),
                WorkId = caseId,
                SourceKind = "Document",
                Rank = 2,
                SourceIdentity = earlierSourceIdentity,
                DataSourceKind = CaseDataCodes.IntakeEvidence,
                DataSourceLabel = "earlier-estimate.pdf",
                Occurrence = "earlier-estimate",
                Value = 24534,
                Unit = "Miles",
                ObservedAtUtc = earlierObservedAt,
                Qualifier = "Reading",
                Registration = "AB12CDE",
                PolicyKey = FiledEstimateReading.MileagePolicyKey,
                PolicyVersion = FiledEstimateReading.MileagePolicyVersion
            };
            seed.WorkMileageCandidates.Add(existingCandidate);
            seed.WorkMileageDecisions.Add(new()
            {
                Id = Guid.NewGuid(),
                CandidateId = existingCandidate.Id,
                Sequence = 1,
                CheckOutcome = "NotCheckedYet",
                Decision = "Standing",
                DecidedAtUtc = earlierObservedAt
            });
            await seed.SaveChangesAsync();
        }
        var generationId = await SeedCurrentGenerationAsync(database, caseId);
        var occurrenceId = await SeedCurrentDocumentAsync(
            database, caseId, 0, "garage-estimate.pdf",
            role: DocumentSemanticRole.Correspondence, source: DocumentSource.ExternalCorrespondence);
        var candidate = await EstimateCandidateAsync(database, occurrenceId);

        await RecordReadingAsync(database, candidate,
            new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, 24534, "miles"));

        await using var verification = await database.CreateContextAsync();
        Assert.Equal("Confirmed", await verification.Set<CaseReportGenerationEntity>()
            .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
        Assert.Equal("24534", await verification.CaseDataFields
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
            .Select(item => item.Value).SingleAsync());
        Assert.Equal("miles", await verification.CaseDataFields
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileageUnit)
            .Select(item => item.Value).SingleAsync());
        var newCandidate = await verification.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == candidate.VersionId.ToString("D"));
        Assert.Equal(candidate.VersionId.ToString("D"), await verification.CaseDataFields
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
            .Select(item => item.SourceIdentity).SingleAsync());
        Assert.Equal("Standing", await verification.WorkMileageDecisions
            .Where(item => item.CandidateId == newCandidate.Id)
            .OrderByDescending(item => item.Sequence).Select(item => item.Decision).FirstAsync());
    }

    /// <summary>
    /// A type staff chose is never overwritten, nor one they changed after
    /// filing, and a mileage the Case holds is never replaced:
    /// with nothing recorded on the Case there is no history line, while an
    /// empty VIN still fills.
    /// </summary>
    [Fact]
    public async Task AStaffTypeAndTheCasesOwnMileageAreKept()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: 41200);
        var chosen = await SeedCurrentDocumentAsync(
            database, caseId, 0, "chosen.pdf", role: DocumentSemanticRole.Correspondence);
        var changed = await SeedCurrentDocumentAsync(
            database, caseId, 1, "changed.pdf", role: DocumentSemanticRole.Correspondence,
            source: DocumentSource.ExternalCorrespondence, sha256: new string('b', 64));
        await using (var context = await database.CreateContextAsync())
        {
            // The Change type's history row names the occurrence.
            context.ActionHistory.Add(new()
            {
                Id = Guid.NewGuid(),
                AggregateType = "case",
                AggregateId = caseId.ToString("D"),
                EventKind = "case_document_type_set",
                ActorKind = nameof(ActorKind.Staff),
                ActorSubjectId = Guid.NewGuid().ToString("D"),
                ActorRolesJson = "[]",
                OccurredAtUtc = DateTimeOffset.UtcNow,
                Outcome = "Succeeded",
                CorrelationId = "type-change",
                Reason = "Staff's choice.",
                BeforeJson = $$"""{"Id":"{{changed:D}}","SemanticRole":"ExternalEstimate"}""",
                AfterJson = $$"""{"Id":"{{changed:D}}","SemanticRole":"Correspondence"}""",
                PolicyVersion = "test"
            });
            await context.SaveChangesAsync();
        }
        var reading = new FiledEstimateReading(DocumentSemanticRole.CeEstimate, "WVWZZZ1KZAW000001", 24534, "miles");

        await RecordReadingAsync(database, await EstimateCandidateAsync(database, chosen), reading);
        await RecordReadingAsync(database, await EstimateCandidateAsync(database, changed), reading);

        await using var verification = await database.CreateContextAsync();
        Assert.All(
            await verification.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId).ToListAsync(),
            item => Assert.Equal(DocumentSemanticRole.Correspondence, item.SemanticRole));
        Assert.Equal(
            "41200",
            (await verification.CaseDataFields
                .SingleAsync(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)).Value);
        Assert.False(await verification.CaseWorkflowEvents.AnyAsync(item => item.EventType == "estimate_read"));
        Assert.Single(await verification.CaseWorkflowEvents
            .Where(item => item.CaseId == caseId && item.EventType == "glass_vin_filled").ToListAsync());
    }

    /// <summary>
    /// While a member of staff edits the Case the reading waits: nothing is
    /// recorded and the recognition is told to read the version again later.
    /// </summary>
    [Fact]
    public async Task AReadingWaitsForTheCaseEditor()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, "audit");
        var occurrenceId = await SeedCurrentDocumentAsync(
            database, caseId, 0, "garage-estimate.pdf", role: DocumentSemanticRole.Other);
        await using (var scope = database.CreateAsyncScope())
        {
            await ClaimLeaseAsync(
                database, scope.ServiceProvider, caseId, ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]));
        }

        var candidate = await EstimateCandidateAsync(database, occurrenceId);

        await Assert.ThrowsAsync<IntakeDependencyUnavailableException>(() => RecordReadingAsync(
            database, candidate, new FiledEstimateReading(DocumentSemanticRole.ExternalEstimate, null, null, null)));

        await using var verification = await database.CreateContextAsync();
        Assert.Equal(
            DocumentSemanticRole.Other,
            (await verification.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId)).SemanticRole);
    }

    /// <summary>The recognition's candidate for the occurrence's version.</summary>
    private static async Task<EstimateRecognitionCandidate> EstimateCandidateAsync(
        LocalDbTestDatabase database,
        Guid occurrenceId)
    {
        await using var context = await database.CreateContextAsync();
        var occurrence = await context.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId);
        var version = await context.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == occurrence.VersionId);
        return new(
            occurrence.CaseId, version.DocumentId, version.Id, version.FileName, version.MediaType,
            version.ContentLength, version.Sha256, IsGenerated: false);
    }

    private static async Task RecordReadingAsync(
        LocalDbTestDatabase database,
        EstimateRecognitionCandidate candidate,
        FiledEstimateReading reading)
    {
        await using var scope = database.CreateAsyncScope();
        var candidates = new EfEstimateRecognitionCandidates(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            TimeProvider.System);
        await candidates.RecordReadingAsync(candidate, reading, CancellationToken.None);
    }

    /// <summary>
    /// The Case's instruction and images complete and its data snapshot
    /// recorded with the instruction's registration, and its mileage or none,
    /// so only the mileage gate keeps it Not ready.
    /// </summary>
    private static async Task SeedCompleteButForMileageAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        long? instructionMileage)
    {
        await using var context = await database.CreateContextAsync();
        var caseEntity = await context.Cases.SingleAsync(item => item.Id == caseId);
        caseEntity.InstructionComplete = true;
        caseEntity.ImagesComplete = true;
        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = caseId,
            CompletenessPolicyKey = "case-workflow",
            CompletenessPolicyVersion = 1,
            CompletenessPolicySatisfied = false,
            AcceptedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)
        };
        AddInstructionFact(CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, "AB12CDE");
        AddInstructionFact(CaseDataFieldNames.VehicleMake, CaseDataCodes.Text, "Ford");
        AddInstructionFact(CaseDataFieldNames.VehicleModel, CaseDataCodes.Text, "Focus");
        if (instructionMileage is { } miles)
        {
            AddInstructionFact(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, miles.ToString(CultureInfo.InvariantCulture));
            AddInstructionFact(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, "miles");
        }

        context.CaseDataSnapshots.Add(snapshot);
        await context.SaveChangesAsync();

        void AddInstructionFact(string fieldName, string valueType, string value) =>
            snapshot.Fields.Add(new()
            {
                WorkId = caseId,
                Snapshot = snapshot,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = valueType,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "instruction-fixture",
                SourceLabel = "instructions.pdf",
                PolicyKey = "qdos_instruction",
                PolicyVersion = 1
            });
    }

    /// <summary>Marks the document as the original report with a reading that states 28,136 miles.</summary>
    private static async Task MarkWithMileageAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        Guid occurrenceId,
        Guid versionId)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
            .ClaimAsync(
                new(caseId, 0, actor, $"report-mileage-lease:{Guid.NewGuid():N}"),
                CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>()
            .MarkAsOriginalReportAsync(
                new MarkAsOriginalReportCommand(
                    caseId,
                    lease.Version,
                    actor,
                    $"report-mileage:{Guid.NewGuid():N}",
                    lease.Token,
                    occurrenceId,
                    versionId),
                Read(new(
                    new string('a', 64), "Connexus Vehicle Assessors", "2026-03-09", null, null, false, 28136, "miles")),
                CancellationToken.None);
    }

    [Fact]
    public async Task RemovedOriginalReportCanBeReplacedButCannotBeMarkedAgain()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var removedOccurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 0, "removed-original-report.pdf");
            var replacementOccurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 1, "replacement-original-report.pdf");
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            OriginalReportRecorded firstMark;

            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(caseId, 0, actor, $"first-original-report-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                firstMark = await scope.ServiceProvider.GetRequiredService<MarkAsOriginalReport>()
                    .ExecuteAsync(
                        new(
                            caseId,
                            lease.Version,
                            actor,
                            $"first-original-report:{Guid.NewGuid():N}",
                            lease.Token,
                            removedOccurrenceId,
                            await VersionIdAsync(database, removedOccurrenceId)),
                        CancellationToken.None);
            }

            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(
                            caseId,
                            firstMark.CaseVersion,
                            actor,
                            $"remove-original-report-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<ILogicallyRemoveDocument>()
                    .ExecuteAsync(
                        new(
                            caseId,
                            removedOccurrenceId,
                            actor,
                            "Superseded original report.",
                            $"remove-original-report:{Guid.NewGuid():N}",
                            lease.Version,
                            lease.Token),
                        CancellationToken.None);
            }

            OriginalReportRecorded replacement;
            await using (var scope = database.CreateAsyncScope())
            {
                var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                    .ClaimAsync(
                        new(
                            caseId,
                            firstMark.CaseVersion + 1,
                            actor,
                            $"replacement-original-report-lease:{Guid.NewGuid():N}"),
                        CancellationToken.None);
                var mark = scope.ServiceProvider.GetRequiredService<MarkAsOriginalReport>();
                var remarkedVersionId = await VersionIdAsync(database, removedOccurrenceId);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    mark.ExecuteAsync(
                        new(
                            caseId,
                            lease.Version,
                            actor,
                            $"remark-removed-original-report:{Guid.NewGuid():N}",
                            lease.Token,
                            removedOccurrenceId,
                            remarkedVersionId),
                        CancellationToken.None));

                replacement = await mark.ExecuteAsync(
                    new(
                        caseId,
                        lease.Version,
                        actor,
                        $"replacement-original-report:{Guid.NewGuid():N}",
                        lease.Token,
                        replacementOccurrenceId,
                        await VersionIdAsync(database, replacementOccurrenceId)),
                    CancellationToken.None);
            }

            Assert.Equal(replacementOccurrenceId, replacement.DocumentOccurrenceId);
            Assert.Equal(firstMark.CaseVersion + 2, replacement.CaseVersion);
            await using var verification = await database.CreateContextAsync();
            var occurrences = await verification.Set<DocumentOccurrenceEntity>()
                .Where(value => value.CaseId == caseId)
                .ToArrayAsync();
            Assert.Equal(
                DocumentSemanticRole.AuditReport,
                occurrences.Single(value => value.Id == removedOccurrenceId).SemanticRole);
            Assert.Equal(
                DocumentSemanticRole.AuditReport,
                occurrences.Single(value => value.Id == replacementOccurrenceId).SemanticRole);
            var documentIds = occurrences.Select(value => value.DocumentId).ToArray();
            var versions = await verification.Set<DocumentVersionEntity>()
                .Where(value => documentIds.Contains(value.DocumentId))
                .ToArrayAsync();
            var removedVersionId = occurrences
                .Single(value => value.Id == removedOccurrenceId)
                .VersionId;
            var replacementVersionId = occurrences
                .Single(value => value.Id == replacementOccurrenceId)
                .VersionId;
            var removedVersion = versions.Single(value => value.Id == removedVersionId);
            Assert.False(removedVersion.IsCurrent);
            Assert.True(removedVersion.IsLogicallyRemoved);
            var replacementVersion = versions.Single(value => value.Id == replacementVersionId);
            Assert.True(replacementVersion.IsCurrent);
            Assert.False(replacementVersion.IsLogicallyRemoved);
            Assert.Equal(
                2,
                await verification.CaseWorkflowEvents.CountAsync(
                    value => value.EventType == "original_report_recorded"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RemovingAFileWritesOneNoteTheOperatorCanActuallySee()
    {
        // The point of this test is the ROUND TRIP, not the row. A note written
        // to CaseHistory persists happily, reports success, and never appears on
        // the Notes tab — which is how the Release 22 note defect reached
        // production. So it is asserted through the store's history read, the
        // same read the Notes section makes.
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(
                    new(caseId, 0, actor, $"removal-note-lease:{Guid.NewGuid():N}"),
                    CancellationToken.None);
            var command = new LogicallyRemoveDocumentCommand(
                caseId,
                occurrenceId,
                actor,
                "Wrong vehicle — the photograph belongs to another claim.",
                $"removal-note:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);

            var remover = scope.ServiceProvider.GetRequiredService<ILogicallyRemoveDocument>();
            await remover.ExecuteAsync(command, CancellationToken.None);
            // Replay must not add a second note.
            await remover.ExecuteAsync(command, CancellationToken.None);

            // Read through ICaseQueryStore — the component that builds the very
            // History collection the Notes tab renders. Asserting the row in
            // CaseWorkflowEvents directly would pass just as happily for a row
            // written to CaseHistory, which is the defect this guards against.
            var history = await scope.ServiceProvider.GetRequiredService<ICaseQueryStore>()
                .ListHistoryAsync(caseId, CancellationToken.None);
            var note = Assert.Single(
                history,
                entry => entry.EventType == "case_document_removed");
            Assert.Equal(command.Reason, note.Reason);
            Assert.Equal(ActorKind.Staff.ToString(), note.ActorKind);
            Assert.Equal(actor.SubjectId.ToString(), note.Actor);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Tagging an image is a Case mutation like any other: it carries the
    /// lease, the expected version and an operation key, moves the version,
    /// and replays exactly. The tag row keeps who applied it and when.
    /// </summary>
    [Fact]
    public async Task TaggingAnImageIsDurableExactlyReplayableAndReversible()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(
                    new(caseId, 0, actor, $"image-tag-lease:{Guid.NewGuid():N}"),
                    CancellationToken.None);
            var command = new TagCaseImageCommand(
                caseId,
                occurrenceId,
                ImageTagVocabulary.ThirdPartyId,
                actor,
                $"image-tag:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);
            var tagger = scope.ServiceProvider.GetRequiredService<ITagCaseImage>();

            await tagger.ExecuteAsync(command, CancellationToken.None);
            await tagger.ExecuteAsync(command, CancellationToken.None);

            long taggedVersion;
            await using (var verification = await database.CreateContextAsync())
            {
                var assignment = await verification.Set<DocumentOccurrenceTagEntity>()
                    .SingleAsync(item => item.OccurrenceId == occurrenceId);
                Assert.Equal(ImageTagVocabulary.ThirdPartyId, assignment.TagId);
                Assert.Equal(nameof(ActorKind.Staff), assignment.AppliedByKind);
                Assert.Equal(actor.SubjectId, assignment.AppliedBySubjectId);
                Assert.Equal(command.OperationKey, assignment.OperationKey);
                var history = await verification.ActionHistory.SingleAsync(item =>
                    item.CorrelationId == command.OperationKey);
                Assert.Equal("case_image_tagged", history.EventKind);
                Assert.Null(history.Reason);
                taggedVersion = await verification.CaseWorkflows
                    .Where(item => item.CaseId == caseId)
                    .Select(item => item.Version)
                    .SingleAsync();
                Assert.Equal(lease.Version + 1, taggedVersion);
            }

            // A second tag under the first operation key is refused, and the
            // tag comes off under its own key.
            await Assert.ThrowsAsync<InvalidOperationException>(() => tagger.ExecuteAsync(
                command with { OperationKey = $"image-tag:{Guid.NewGuid():N}", ExpectedCaseVersion = taggedVersion },
                CancellationToken.None));
            // The tag mutation consumed the lease it was given — every real
            // mutation clears it on completion, the same as any other Case
            // edit — so the untag needs a lease claimed fresh against the
            // post-tag version.
            var untagLease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(
                    new(caseId, taggedVersion, actor, $"image-untag-lease:{Guid.NewGuid():N}"),
                    CancellationToken.None);
            var untagCommand = new UntagCaseImageCommand(
                caseId,
                occurrenceId,
                ImageTagVocabulary.ThirdPartyId,
                actor,
                $"image-untag:{Guid.NewGuid():N}",
                taggedVersion,
                untagLease.Token);
            var untagger = scope.ServiceProvider.GetRequiredService<IUntagCaseImage>();
            await untagger.ExecuteAsync(untagCommand, CancellationToken.None);
            await untagger.ExecuteAsync(untagCommand, CancellationToken.None);

            await using var afterRemoval = await database.CreateContextAsync();
            Assert.Empty(await afterRemoval.Set<DocumentOccurrenceTagEntity>()
                .Where(item => item.OccurrenceId == occurrenceId)
                .ToArrayAsync());
            Assert.Equal(
                "case_image_untagged",
                await afterRemoval.ActionHistory
                    .Where(item => item.CorrelationId == untagCommand.OperationKey)
                    .Select(item => item.EventKind)
                    .SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A new image is in the report (operator, 26 September 2026). Tagging it
    /// Third party takes it out at once and moves its preparation version;
    /// staff may put it back with In report, which replays exactly.
    /// </summary>
    [Fact]
    public async Task ANewImageIsInTheReportAndTaggingItThirdPartyTakesItOut()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            Assert.True((await OccurrenceAsync(database, occurrenceId)).InReport);

            var lease = await leases.ClaimAsync(
                new(caseId, 0, actor, $"third-party-lease:{Guid.NewGuid():N}"), CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ITagCaseImage>().ExecuteAsync(
                new(caseId, occurrenceId, ImageTagVocabulary.ThirdPartyId, actor,
                    $"third-party-tag:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            var takenOut = await OccurrenceAsync(database, occurrenceId);
            Assert.False(takenOut.InReport);
            Assert.Null(takenOut.SupportingOrder);
            Assert.Equal(1, takenOut.PreparationVersion);

            var putBackLease = await leases.ClaimAsync(
                new(caseId, lease.Version + 1, actor, $"in-report-lease:{Guid.NewGuid():N}"), CancellationToken.None);
            var putBack = new SetCaseImageInReportCommand(
                caseId, occurrenceId, true, actor, $"in-report:{Guid.NewGuid():N}", lease.Version + 1, putBackLease.Token);
            var inReport = scope.ServiceProvider.GetRequiredService<ISetCaseImageInReport>();
            await inReport.ExecuteAsync(putBack, CancellationToken.None);
            await inReport.ExecuteAsync(putBack, CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var back = await verification.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId);
            Assert.True(back.InReport);
            Assert.Equal(2, back.PreparationVersion);
            Assert.Equal(
                "case_image_in_report",
                await verification.ActionHistory
                    .Where(item => item.CorrelationId == putBack.OperationKey)
                    .Select(item => item.EventKind)
                    .SingleAsync());
            Assert.Equal(
                lease.Version + 2,
                await verification.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// The tag decides how an image in the report prints (operator, 26
    /// September 2026): tagging one image Overview clears the image blocker
    /// with no Case save, the Close-up being optional (operator, 7 October
    /// 2026), and tagging stales the current report.
    /// </summary>
    [Fact]
    public async Task TaggingOneOverviewAndOneCloseUpClearsTheImageBlockerWithoutACaseSave()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var overview = await SeedCurrentImageAsync(database, caseId);
            var closeUp = await SeedCurrentImageAsync(database, caseId);
            var generationId = await SeedCurrentGenerationAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var queries = scope.ServiceProvider.GetRequiredService<ICaseAssetPreparationQueries>();
            var tagger = scope.ServiceProvider.GetRequiredService<ITagCaseImage>();
            Assert.Equal(
                [CaseReportReadiness.OverviewImageRequirement],
                ImageBlockers(await queries.ListForCaseAsync(caseId, CancellationToken.None)));

            var version = 0L;
            foreach (var (occurrenceId, tagId) in new[]
            {
                (overview, ImageTagVocabulary.OverviewId),
                (closeUp, ImageTagVocabulary.CloseUpId),
            })
            {
                var lease = await leases.ClaimAsync(
                    new(caseId, version, actor, $"tag-lease:{Guid.NewGuid():N}"), CancellationToken.None);
                await tagger.ExecuteAsync(
                    new(caseId, occurrenceId, tagId, actor, $"tag:{Guid.NewGuid():N}", lease.Version, lease.Token),
                    CancellationToken.None);
                version = lease.Version + 1;
            }

            Assert.Empty(ImageBlockers(await queries.ListForCaseAsync(caseId, CancellationToken.None)));
            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                nameof(CaseReportGenerationState.Stale),
                await verification.Set<CaseReportGenerationEntity>()
                    .Where(item => item.Id == generationId)
                    .Select(item => item.State)
                    .SingleAsync());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A tag that takes an image out of the report says so on the Case
    /// history, as staff taking it out does. The tag replays exactly, and
    /// taking the tag off leaves the image out: staff put it back.
    /// </summary>
    [Theory]
    [InlineData("00000000-0000-4000-8000-0000000017a3")]
    [InlineData("00000000-0000-4000-8000-0000000017a4")]
    public async Task ATagThatTakesAnImageOutWritesTheHistoryLineAndUntaggingLeavesItOut(string tag)
    {
        var tagId = Guid.Parse(tag);
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var tagger = scope.ServiceProvider.GetRequiredService<ITagCaseImage>();

            var lease = await leases.ClaimAsync(
                new(caseId, 0, actor, $"tag-lease:{Guid.NewGuid():N}"), CancellationToken.None);
            var tagged = new TagCaseImageCommand(
                caseId, occurrenceId, tagId, actor, $"tag:{Guid.NewGuid():N}", lease.Version, lease.Token);
            await tagger.ExecuteAsync(tagged, CancellationToken.None);
            await tagger.ExecuteAsync(tagged, CancellationToken.None);

            await using (var verification = await database.CreateContextAsync())
            {
                var history = await verification.ActionHistory.AsNoTracking()
                    .Where(item => item.AggregateType == "case_document" && item.AggregateId == caseId.ToString("D"))
                    .ToListAsync();
                Assert.Single(history, item => item.EventKind == "case_image_tagged");
                var takenOut = Assert.Single(history, item => item.EventKind == "case_image_out_of_report");
                Assert.NotEqual(tagged.OperationKey, takenOut.CorrelationId);
                Assert.Equal(actor.SubjectId, takenOut.ActorSubjectId);
                Assert.Contains(occurrenceId.ToString("D"), takenOut.AfterJson, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("\"inReport\":false", takenOut.AfterJson, StringComparison.Ordinal);
            }

            var untagLease = await leases.ClaimAsync(
                new(caseId, lease.Version + 1, actor, $"untag-lease:{Guid.NewGuid():N}"), CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<IUntagCaseImage>().ExecuteAsync(
                new(caseId, occurrenceId, tagId, actor, $"untag:{Guid.NewGuid():N}", untagLease.Version, untagLease.Token),
                CancellationToken.None);

            var untagged = await OccurrenceAsync(database, occurrenceId);
            Assert.False(untagged.InReport);
            Assert.Equal(1, untagged.PreparationVersion);
            await using var after = await database.CreateContextAsync();
            Assert.Empty(await after.Set<DocumentOccurrenceTagEntity>()
                .Where(item => item.OccurrenceId == occurrenceId)
                .ToListAsync());
            Assert.Equal(
                0,
                await after.ActionHistory.CountAsync(item =>
                    item.AggregateId == caseId.ToString("D") && item.EventKind == "case_image_in_report"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A tag that leaves the image in the report writes no report line: an
    /// image already out stays out and says nothing more.
    /// </summary>
    [Fact]
    public async Task TaggingAnImageAlreadyOutOfTheReportWritesNoSecondHistoryLine()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var tagger = scope.ServiceProvider.GetRequiredService<ITagCaseImage>();

            var version = 0L;
            foreach (var tagId in new[] { ImageTagVocabulary.ThirdPartyId, ImageTagVocabulary.ReflectionId })
            {
                var lease = await leases.ClaimAsync(
                    new(caseId, version, actor, $"tag-lease:{Guid.NewGuid():N}"), CancellationToken.None);
                await tagger.ExecuteAsync(
                    new(caseId, occurrenceId, tagId, actor, $"tag:{Guid.NewGuid():N}", lease.Version, lease.Token),
                    CancellationToken.None);
                version = lease.Version + 1;
            }

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                1,
                await verification.ActionHistory.CountAsync(item =>
                    item.AggregateId == caseId.ToString("D") && item.EventKind == "case_image_out_of_report"));
            Assert.Equal(1, (await OccurrenceAsync(database, occurrenceId)).PreparationVersion);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Whether the report uses an image is one of the facts a generation
    /// freezes, so switching In report makes the current generation stale.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchingInReportMakesTheCurrentGenerationStale(bool putBackIn)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await SeedCurrentImageAsync(database, caseId);
            var switched = await SeedCurrentImageAsync(database, caseId);
            if (putBackIn)
            {
                await using var seed = await database.CreateContextAsync();
                (await seed.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == switched)).InReport = false;
                await seed.SaveChangesAsync();
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, 0, actor, $"in-report-lease:{Guid.NewGuid():N}"), CancellationToken.None);

            await scope.ServiceProvider.GetRequiredService<ISetCaseImageInReport>().ExecuteAsync(
                new(caseId, switched, putBackIn, actor, $"in-report:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var generation = await verification.Set<CaseReportGenerationEntity>()
                .SingleAsync(item => item.Id == generationId);
            Assert.Equal(nameof(CaseReportGenerationState.Stale), generation.State);
            Assert.Equal(putBackIn, (await OccurrenceAsync(database, switched)).InReport);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A document's type changes as any Case change does: under the
    /// lease and the version, once for an operation key, moving the version,
    /// ending the lease and putting the typed reason on the Notes timeline. A
    /// retry is answered as applied rather than refused as already that type,
    /// and the key reused for another type conflicts. A Report sent Case's
    /// documents may be retyped.
    /// </summary>
    [Fact]
    public async Task SettingADocumentTypeIsDurableReplaySafeAndOnTheTimeline()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentDocumentAsync(
                database, caseId, 0, "calculation-sheet.pdf", role: DocumentSemanticRole.Other);
            await using (var seed = await database.CreateContextAsync())
            {
                (await seed.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State =
                    nameof(CaseLifecycleState.ReportSent);
                await seed.SaveChangesAsync();
            }

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            var command = new SetDocumentTypeCommand(
                caseId,
                occurrenceId,
                await VersionIdAsync(database, occurrenceId),
                DocumentSemanticRole.ExternalEstimate,
                actor,
                "The Glass's calculation sheet was filed as Other.",
                $"document-type:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);
            var setType = scope.ServiceProvider.GetRequiredService<ISetDocumentType>();

            await setType.ExecuteAsync(command, CancellationToken.None);
            await setType.ExecuteAsync(command, CancellationToken.None);
            await Assert.ThrowsAsync<CaseOperationConflictException>(() => setType.ExecuteAsync(
                command with { NewRole = DocumentSemanticRole.ValuationEvidence }, CancellationToken.None));

            Assert.Equal(DocumentSemanticRole.ExternalEstimate, (await OccurrenceAsync(database, occurrenceId)).SemanticRole);
            await using var verification = await database.CreateContextAsync();
            var workflow = await verification.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
            Assert.Equal(lease.Version + 1, workflow.Version);
            Assert.Null(workflow.EditLeaseHolder);
            var history = await scope.ServiceProvider.GetRequiredService<ICaseQueryStore>()
                .ListHistoryAsync(caseId, CancellationToken.None);
            var note = Assert.Single(history, entry => entry.EventType == "case_document_type_set");
            Assert.Equal(command.Reason, note.Reason);
            Assert.Equal(actor.SubjectId.ToString(), note.Actor);
            var change = await verification.ActionHistory.SingleAsync(item => item.EventKind == "case_document_type_set");
            Assert.Contains("\"SemanticRole\":\"Other\"", change.BeforeJson, StringComparison.Ordinal);
            Assert.Contains("\"SemanticRole\":\"ExternalEstimate\"", change.AfterJson, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// The refusals a change of type answers before it writes anything: another
    /// Case's document, a version that is not the live one, Image for a file
    /// that is not a JPEG or PNG, the type the document already has, and a
    /// Closed Case.
    /// </summary>
    [Fact]
    public async Task ASetTypeRefusesWhatTheOwnersKeep()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var otherCaseId = await SeedCaseAsync(database, sequence: 2);
            var document = await SeedCurrentDocumentAsync(database, caseId, 0, "instruction.pdf");
            var superseded = await SeedCurrentDocumentAsync(database, caseId, 1, "superseded.pdf");
            var removed = await SeedCurrentDocumentAsync(database, caseId, 2, "removed.pdf");
            var otherCaseDocument = await SeedCurrentDocumentAsync(database, otherCaseId, 0, "other-case.pdf");
            await using (var seed = await database.CreateContextAsync())
            {
                var supersededVersion = await VersionIdAsync(database, superseded);
                var removedVersion = await VersionIdAsync(database, removed);
                (await seed.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == supersededVersion)).IsCurrent = false;
                var removal = await seed.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == removedVersion);
                removal.IsLogicallyRemoved = true;
                removal.IsCurrent = false;
                await seed.SaveChangesAsync();
            }

            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            var store = scope.ServiceProvider.GetRequiredService<ISetDocumentTypeStore>();
            async Task<SetDocumentTypeCommand> CommandAsync(Guid occurrenceId, DocumentSemanticRole role) => new(
                caseId,
                occurrenceId,
                await VersionIdAsync(database, occurrenceId),
                role,
                actor,
                "Filed as the wrong type.",
                $"document-type-refused:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);

            var retired = await CommandAsync(document, DocumentSemanticRole.EngineerReport);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                store.SetDocumentTypeAsync(retired, read: null, CancellationToken.None));

            foreach (var refused in new[]
            {
                await CommandAsync(otherCaseDocument, DocumentSemanticRole.ExternalEstimate),
                await CommandAsync(superseded, DocumentSemanticRole.ExternalEstimate),
                await CommandAsync(removed, DocumentSemanticRole.ExternalEstimate),
                await CommandAsync(document, DocumentSemanticRole.Image),
                await CommandAsync(document, DocumentSemanticRole.Instruction)
            })
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    store.SetDocumentTypeAsync(refused, read: null, CancellationToken.None));
            }

            await using (var seed = await database.CreateContextAsync())
            {
                (await seed.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State =
                    nameof(CaseLifecycleState.PrincipalCancelled);
                await seed.SaveChangesAsync();
            }
            await Assert.ThrowsAsync<CaseTerminalMutationException>(async () =>
                await store.SetDocumentTypeAsync(
                    await CommandAsync(document, DocumentSemanticRole.ExternalEstimate), read: null, CancellationToken.None));

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                lease.Version,
                await verification.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
            Assert.All(
                await verification.Set<DocumentOccurrenceEntity>().ToArrayAsync(),
                occurrence => Assert.Equal(DocumentSemanticRole.Instruction, occurrence.SemanticRole));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A change to Audit report is Mark as original report's act: the
    /// Audit report role, the Original report cells from the document's own
    /// reading and the original-report history under the typed reason, on a
    /// second document as on the first. Changing both to another type brings
    /// back Original report missing and takes their values off the Case.
    /// </summary>
    [Fact]
    public async Task SettingAuditReportRunsTheMarkBody()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            var report = await SeedCurrentDocumentAsync(database, caseId, 0, "laird-report.pdf");
            var second = await SeedCurrentDocumentAsync(database, caseId, 1, "second-report.pdf");
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var reading = new OriginalReportReading(
                new string('a', 64), "Laird Assessors", "2026-09-01", "roadworthy", "repairable", false);
            const string reason = "The original report arrived as an instruction.";
            CaseEditLease lease;

            await using (var scope = database.CreateAsyncScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<ISetDocumentTypeStore>();
                lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
                await store.SetDocumentTypeAsync(
                    new(caseId, report, await VersionIdAsync(database, report), DocumentSemanticRole.AuditReport,
                        actor, reason, $"document-type-audit:{Guid.NewGuid():N}", lease.Version, lease.Token),
                    Read(reading),
                    CancellationToken.None);

                lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
                await store.SetDocumentTypeAsync(
                    new(caseId, second, await VersionIdAsync(database, second), DocumentSemanticRole.AuditReport,
                        actor, reason, $"document-type-second-audit:{Guid.NewGuid():N}", lease.Version, lease.Token),
                    Read(reading with { Assessor = "Connexus Vehicle Assessors" }),
                    CancellationToken.None);
            }

            await using (var verification = await database.CreateContextAsync())
            {
                Assert.Equal(DocumentSemanticRole.AuditReport, (await OccurrenceAsync(database, report)).SemanticRole);
                Assert.Equal(DocumentSemanticRole.AuditReport, (await OccurrenceAsync(database, second)).SemanticRole);
                var reasons = await verification.CaseWorkflowEvents
                    .Where(item => item.CaseId == caseId && item.EventType == "original_report_recorded")
                    .Select(item => item.Reason)
                    .ToArrayAsync();
                Assert.Equal(2, reasons.Length);
                Assert.All(reasons, item => Assert.Equal(reason, item));
                var cells = await verification.CaseAssessmentFields
                    .Where(item => item.WorkId == caseId)
                    .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
                Assert.Equal("Laird Assessors", cells[AssessmentVocabulary.OriginalReportAssessor]);
            }

            foreach (var occurrenceId in new[] { report, second })
            {
                await using var scope = database.CreateAsyncScope();
                lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
                await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                    new(caseId, occurrenceId, await VersionIdAsync(database, occurrenceId), DocumentSemanticRole.Other,
                        actor, "Not the original report after all.", $"document-type-away:{Guid.NewGuid():N}",
                        lease.Version, lease.Token),
                    CancellationToken.None);
            }

            await using (var verification = await database.CreateContextAsync())
            {
                var roles = await verification.Set<DocumentOccurrenceEntity>()
                    .Where(item => item.CaseId == caseId)
                    .Select(item => item.SemanticRole)
                    .ToArrayAsync();
                Assert.True(OriginalReportPolicy.IsMissing(
                    CaseType.Audit,
                    AuditWorkflowKind.OriginalEngineerReport,
                    null,
                    roles.Contains(DocumentSemanticRole.AuditReport)));
                Assert.False(await verification.CaseAssessmentFields.AnyAsync(item => item.WorkId == caseId));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// Only Image is read by the report's image set, so a change to or from it
    /// makes a current generation stale, as a tag does; a change between two
    /// other types leaves the generation current.
    /// </summary>
    [Theory]
    [InlineData("image to other", true)]
    [InlineData("other to image", true)]
    [InlineData("pdf to estimate", false)]
    public async Task ChangingToOrFromImageMakesTheCurrentGenerationStale(string change, bool stale)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await SeedCurrentImageAsync(database, caseId);
            var (occurrenceId, newRole) = change switch
            {
                "image to other" => (await SeedCurrentImageAsync(database, caseId), DocumentSemanticRole.Other),
                "other to image" => (await SeedCurrentImageAsync(database, caseId), DocumentSemanticRole.Image),
                _ => (await SeedCurrentDocumentAsync(database, caseId, 9, "estimate.pdf"), DocumentSemanticRole.ExternalEstimate)
            };
            if (change == "other to image")
            {
                await using var seed = await database.CreateContextAsync();
                (await seed.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId)).SemanticRole =
                    DocumentSemanticRole.Other;
                // A retype to Image completes the Case's images through the
                // one completion owner, which reads the Case's data snapshot
                // as every Case created in production has one.
                seed.CaseDataSnapshots.Add(new CaseDataSnapshotEntity
                {
                    WorkId = caseId,
                    CompletenessPolicyKey = "case-workflow",
                    CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = false,
                    AcceptedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)
                });
                await seed.SaveChangesAsync();
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);

            await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                new(caseId, occurrenceId, await VersionIdAsync(database, occurrenceId), newRole, actor,
                    "Filed as the wrong type.", $"document-type-image:{Guid.NewGuid():N}", lease.Version, lease.Token),
                CancellationToken.None);

            await using var verification = await database.CreateContextAsync();
            var generation = await verification.Set<CaseReportGenerationEntity>()
                .SingleAsync(item => item.Id == generationId);
            Assert.Equal(
                stale ? nameof(CaseReportGenerationState.Stale) : nameof(CaseReportGenerationState.Confirmed),
                generation.State);
            Assert.Equal(newRole, (await OccurrenceAsync(database, occurrenceId)).SemanticRole);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A replayed add still answers after the document's type was changed or
    /// it was marked as the original report: the replay is compared with the
    /// type the add filed, so the same inputs replay and another type, the one
    /// it has now included, still conflicts.
    /// </summary>
    [Fact]
    public async Task AReplayedAddStillAnswersAfterItsTypeIsSet()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database, "audit");
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var addDocument = scope.ServiceProvider.GetRequiredService<IAddCaseDocument>();
            async Task<AddCaseDocumentCommand> AddCommandAsync(string fileName)
            {
                var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
                return new(
                    caseId,
                    fileName,
                    "application/pdf",
                    System.Text.Encoding.UTF8.GetBytes(fileName),
                    DocumentSemanticRole.Other,
                    DocumentSource.StaffUpload,
                    $"replayed-add:{Guid.NewGuid():N}",
                    actor,
                    $"document-add:{Guid.NewGuid():N}",
                    lease.Version,
                    lease.Token);
            }

            var retyped = await AddCommandAsync("retyped.pdf");
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => addDocument.ExecuteAsync(
                retyped with { SemanticRole = DocumentSemanticRole.EngineerReport }, CancellationToken.None));
            var retypedAdd = await addDocument.ExecuteAsync(retyped, CancellationToken.None);
            var typeLease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await scope.ServiceProvider.GetRequiredService<ISetDocumentType>().ExecuteAsync(
                new(caseId, retypedAdd.Occurrence.Id, retypedAdd.Version.Id, DocumentSemanticRole.ExternalEstimate, actor,
                    "An Audatex estimate.", $"document-type-replay:{Guid.NewGuid():N}", typeLease.Version, typeLease.Token),
                CancellationToken.None);

            var marked = await AddCommandAsync("marked.pdf");
            var markedAdd = await addDocument.ExecuteAsync(marked, CancellationToken.None);

            // A file stored before Engineer report was withdrawn can still be read, marked and replayed.
            await using (var before = await database.CreateContextAsync())
            {
                var occurrence = await before.Set<DocumentOccurrenceEntity>()
                    .SingleAsync(item => item.Id == markedAdd.Occurrence.Id);
                occurrence.SemanticRole = DocumentSemanticRole.EngineerReport;
                await before.SaveChangesAsync();
            }
            marked = marked with { SemanticRole = DocumentSemanticRole.EngineerReport };
            var earlier = await addDocument.FindReplayAsync(marked, CancellationToken.None);
            Assert.Equal(DocumentSemanticRole.EngineerReport, earlier?.Occurrence.SemanticRole);
            var markLease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
            await scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>().MarkAsOriginalReportAsync(
                new(caseId, markLease.Version, actor, $"original-report-replay:{Guid.NewGuid():N}", markLease.Token,
                    markedAdd.Occurrence.Id, markedAdd.Version.Id),
                OriginalReportRead.FailedForNow,
                CancellationToken.None);

            foreach (var (command, added, current) in new[]
            {
                (retyped, retypedAdd, DocumentSemanticRole.ExternalEstimate),
                (marked, markedAdd, DocumentSemanticRole.AuditReport)
            })
            {
                var replay = await addDocument.ExecuteAsync(command, CancellationToken.None);
                Assert.True(replay.IsReplay);
                Assert.Equal(added.Occurrence.Id, replay.Occurrence.Id);
                Assert.Equal(current, replay.Occurrence.SemanticRole);
                // The type it has now is not the type the add filed, so it conflicts too.
                foreach (var role in new[] { DocumentSemanticRole.Correspondence, current })
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(() => addDocument.ExecuteAsync(
                        command with { SemanticRole = role }, CancellationToken.None));
                }
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A second marked report leaves the first one's details in the Case's
    /// cells and the Inspection date its own gave: the second keeps its
    /// details and its figures beside them.
    /// </summary>
    [Fact]
    public Task ASecondMarkedReportKeepsTheFirstsValues() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var second = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");

        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
        await MarkReportAsync(database, caseId, second, Read(LairdReading));

        AssertDetails(ConnexusReading, await DetailCellsAsync(database, caseId));
        Assert.Equal("2026-03-09", await InspectionDateAsync(database, caseId));
        var firstRows = await ReportValuesAsync(database, first);
        Assert.Equal("6143.90", firstRows[OriginalReportFields.RepairCostIncVat]);
        Assert.DoesNotContain(AssessmentVocabulary.OriginalReportAssessor, firstRows.Keys);
        var secondRows = await ReportValuesAsync(database, second);
        Assert.Equal("2150.00", secondRows[OriginalReportFields.RepairCostIncVat]);
        AssertDetails(LairdReading, secondRows);
        Assert.True(
            (await OccurrenceAsync(database, first)).OriginalReportMarkedAtUtc
            < (await OccurrenceAsync(database, second)).OriginalReportMarkedAtUtc);
    });

    /// <summary>
    /// Any Case may have a report marked, and Mark, Change type and Add each
    /// record the same: the type, the time, the figures, and the four details
    /// in the Case's cells on a standalone Audit, with the report elsewhere.
    /// </summary>
    [Theory]
    [InlineData("inspection", "mark")]
    [InlineData("inspection", "type")]
    [InlineData("inspection", "add")]
    [InlineData("audit", "mark")]
    [InlineData("audit", "type")]
    [InlineData("audit", "add")]
    public Task MarkingGivesOneResultOnEveryCaseTypeAndRoute(string caseType, string route) =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database, caseType);
            Guid report;
            if (route == "add")
            {
                report = (await AddReportAsync(database, caseId, ConnexusReading)).Occurrence.Id;
            }
            else
            {
                report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
                if (route == "mark")
                {
                    await MarkReportAsync(database, caseId, report, Read(ConnexusReading));
                }
                else
                {
                    await ChangeTypeAsync(
                        database, caseId, report, DocumentSemanticRole.AuditReport, Read(ConnexusReading));
                }
            }

            var occurrence = await OccurrenceAsync(database, report);
            Assert.Equal(DocumentSemanticRole.AuditReport, occurrence.SemanticRole);
            Assert.Equal(OriginalReportReadState.Read, occurrence.OriginalReportReadState);
            Assert.NotNull(occurrence.OriginalReportMarkedAtUtc);
            var rows = await ReportValuesAsync(database, report);
            var cells = await DetailCellsAsync(database, caseId);
            Assert.Equal("6143.90", rows[OriginalReportFields.RepairCostIncVat]);
            if (caseType == "audit")
            {
                AssertDetails(ConnexusReading, cells);
                Assert.DoesNotContain(AssessmentVocabulary.OriginalReportAssessor, rows.Keys);
            }
            else
            {
                AssertDetails(ConnexusReading, rows);
                Assert.Empty(cells);
            }

            await using var verification = await database.CreateContextAsync();
            Assert.Equal(1, await verification.CaseWorkflows
                .Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
            Assert.Equal(1, await verification.CaseWorkflowEvents.CountAsync(
                item => item.CaseId == caseId && item.EventType == "original_report_recorded"));
        });

    /// <summary>
    /// An Audit's four details are its first marked report's: they move to the
    /// next one when the first is removed or becomes another type, what staff
    /// typed for a report goes and comes back with it, and with none left the
    /// declared verdict fills Repairable status again.
    /// </summary>
    [Fact]
    public Task TheAuditsFourValuesFollowItsFirstMarkedReport() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var second = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");
        await using (var context = await database.CreateContextAsync())
        {
            (await context.Cases.SingleAsync(item => item.Id == caseId)).StandaloneAuditAssessment = "total_loss";
            await context.SaveChangesAsync();
        }

        // The declared verdict disagrees with this report, so its Outcome stays blank wherever it goes.
        var asLeft = ConnexusReading with { Assessor = "Typed by staff", Outcome = null };
        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
        await MarkReportAsync(database, caseId, second, Read(LairdReading));
        await using (var context = await database.CreateContextAsync())
        {
            var assessor = await context.CaseAssessmentFields.SingleAsync(item =>
                item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.OriginalReportAssessor);
            assessor.Value = "Typed by staff";
            assessor.RecordedByKind = nameof(ActorKind.Staff);
            assessor.RecordedBy = "staff-engineer";
            await context.SaveChangesAsync();
        }

        await ChangeTypeAsync(database, caseId, first, DocumentSemanticRole.Other);

        AssertDetails(LairdReading, await DetailCellsAsync(database, caseId));
        Assert.Equal("2026-04-12", await InspectionDateAsync(database, caseId));
        Assert.Null((await OccurrenceAsync(database, first)).OriginalReportMarkedAtUtc);
        AssertDetails(asLeft, await ReportValuesAsync(database, first));
        Assert.DoesNotContain(
            AssessmentVocabulary.OriginalReportAssessor, (await ReportValuesAsync(database, second)).Keys);

        await RemoveReportAsync(database, caseId, second);

        Assert.Equal(
            "total_loss", Assert.Single(await DetailCellsAsync(database, caseId)).Value);
        Assert.Equal("2026-04-12", await InspectionDateAsync(database, caseId));
        AssertDetails(LairdReading, await ReportValuesAsync(database, second));

        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));

        AssertDetails(asLeft, await DetailCellsAsync(database, caseId));
        Assert.Equal("2026-03-09", await InspectionDateAsync(database, caseId));
    });

    /// <summary>
    /// With the last marked report gone the declared verdict stands in Outcome
    /// again, and the next report marked reconciles with it as the first did.
    /// One promoted to first while another is marked brings only its own
    /// outcome, blank when it printed none it can hold.
    /// </summary>
    [Theory]
    [InlineData(null, false, "total_loss", null)]
    [InlineData("total_loss", false, "total_loss", "total_loss")]
    [InlineData("repairable", false, null, "repairable")]
    [InlineData(null, true, null, null)]
    public Task ANewFirstReportSettlesOutcomeWithTheDeclaredVerdict(
        string? printed, bool unreadable, string? afterLastUnmark, string? afterPromotion) =>
        WithDatabaseAsync(async database =>
        {
            var reading = LairdReading with { Outcome = printed, OutcomeUnreadable = unreadable };

            Assert.Equal(afterLastUnmark, await OutcomeAsync(markedWhileFirstStands: false));
            Assert.Equal(afterPromotion, await OutcomeAsync(markedWhileFirstStands: true));

            async Task<string?> OutcomeAsync(bool markedWhileFirstStands)
            {
                var caseId = await SeedCaseAsync(database, "audit", markedWhileFirstStands ? 2 : 1);
                await using (var context = await database.CreateContextAsync())
                {
                    (await context.Cases.SingleAsync(item => item.Id == caseId)).StandaloneAuditAssessment = "total_loss";
                    await context.SaveChangesAsync();
                }
                var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
                var next = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");
                await MarkReportAsync(database, caseId, first, Read(ConnexusReading with { Outcome = "total_loss" }));
                if (markedWhileFirstStands)
                {
                    await MarkReportAsync(database, caseId, next, Read(reading));
                    await ChangeTypeAsync(database, caseId, first, DocumentSemanticRole.Other);
                }
                else
                {
                    await ChangeTypeAsync(database, caseId, first, DocumentSemanticRole.Other);
                    Assert.Equal(
                        "total_loss",
                        (await DetailCellsAsync(database, caseId))[AssessmentVocabulary.OriginalReportOutcome]);
                    await MarkReportAsync(database, caseId, next, Read(reading));
                }

                var cells = await DetailCellsAsync(database, caseId);
                Assert.Equal("Laird Assessors", cells[AssessmentVocabulary.OriginalReportAssessor]);
                return cells.GetValueOrDefault(AssessmentVocabulary.OriginalReportOutcome);
            }
        });

    /// <summary>
    /// The report intake identified is an Audit's first from its creation. One
    /// marked while custody has still to file it is second, and stays second
    /// when it is filed.
    /// </summary>
    [Fact]
    public Task AReportMarkedBeforeIntakesOwnIsFiledStaysSecond() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedUnfiledIntakeReportAsync(database, caseId);
        var marked = await SeedCurrentDocumentAsync(database, caseId, 0, "laird-report.pdf");

        await MarkReportAsync(database, caseId, marked, Read(LairdReading));

        AssertDetails(ConnexusReading, await DetailCellsAsync(database, caseId));
        AssertDetails(LairdReading, await ReportValuesAsync(database, marked));

        await using (var context = await database.CreateContextAsync())
        {
            (await context.Cases.SingleAsync(item => item.Id == caseId)).CustodyState = "confirmed";
            await context.SaveChangesAsync();
        }
        var filed = await SeedCurrentDocumentAsync(
            database, caseId, 1, "connexus-report.pdf",
            role: DocumentSemanticRole.AuditReport, source: DocumentSource.Intake);
        await ChangeTypeAsync(database, caseId, filed, DocumentSemanticRole.Other);

        AssertDetails(LairdReading, await DetailCellsAsync(database, caseId));
        AssertDetails(ConnexusReading, await ReportValuesAsync(database, filed));
    });

    /// <summary>
    /// Adding a file as an original report files it, marks it and fills what
    /// it printed in the one Case version an add takes, and a replay of the
    /// add writes nothing more.
    /// </summary>
    [Fact]
    public Task AnAddedOriginalReportIsFiledAndFilledInOneVersion() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var replayed = new List<AddCaseDocumentResult>();

        var added = await AddReportAsync(database, caseId, ConnexusReading, replayed);

        Assert.False(added.IsReplay);
        var replay = Assert.Single(replayed);
        Assert.True(replay.IsReplay);
        Assert.Equal(added.Occurrence.Id, replay.Occurrence.Id);
        AssertDetails(ConnexusReading, await DetailCellsAsync(database, caseId));
        Assert.Equal("2026-03-09", await InspectionDateAsync(database, caseId));
        await using var verification = await database.CreateContextAsync();
        Assert.Equal(1, await verification.CaseWorkflows
            .Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
        var recorded = await verification.CaseWorkflowEvents.SingleAsync(
            item => item.CaseId == caseId && item.EventType == "original_report_recorded");
        Assert.Equal("Original report: connexus-report.pdf", recorded.Reason);
        Assert.Equal("28136", await verification.CaseDataFields
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
            .Select(item => item.Value).SingleAsync());
    });

    [Fact]
    public Task AnOriginalReportAddedBeforeTheFolderCountsAtOnceAndIsReadFromStorageOnlyAfterFiling() =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            await database.ExecuteAsync(
                $"UPDATE Cases SET CustodyRootRemoteId = NULL, CustodyState = N'pending', CustodyConfirmedAtUtc = NULL WHERE Id = '{caseId:D}'");
            await using var scope = database.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var factory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            var content = new ManagedOnlyDocumentContentStore(services.GetRequiredService<IDocumentContentStore>())
            {
                RequiresCaseRootFolder = true
            };
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var store = new EfDocumentCustodyStore(factory, content, TimeProvider.System, cache,
                quarantineArtifactStore: services.GetRequiredService<IIntakeQuarantineArtifactStore>());
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await ClaimLeaseAsync(database, services, caseId, actor);
            var command = new AddCaseDocumentCommand(
                caseId, "report.pdf", "application/pdf", "%PDF original report"u8.ToArray(),
                DocumentSemanticRole.AuditReport, DocumentSource.StaffUpload, "added-report", actor,
                "pending-original", lease.Version, lease.Token);
            var token = CancellationToken.None;
            var reports = UnreadReports(database);
            Assert.True(await MissingAsync());

            var added = await store.AddAsync(command, OriginalReportRead.FailedForNow, token);

            Assert.False(await MissingAsync());
            Assert.Equal(DocumentCustodyStatus.Pending, added.Version.CustodyStatus);
            Assert.Empty(content.Addresses);
            var replay = await store.FindReplayAsync(command, token);
            Assert.NotNull(replay);
            Assert.True(replay.IsReplay);
            Assert.Equal(added.Occurrence.Id, replay.Occurrence.Id);
            Assert.Equal(added.Version.Id, replay.Version.Id);
            Assert.Empty(await reports.ListAsync(1, token));
            var report = new UnreadOriginalReport(caseId, added.Occurrence.Id, added.Version.DocumentId,
                added.Version.Id, command.FileName, command.MediaType, command.Content.Length, added.Version.Sha256);
            var reading = Read(ConnexusReading with { Sha256 = report.Sha256 });
            Assert.False(await reports.RecordAsync(report, reading, token));

            await database.ExecuteAsync(
                $"UPDATE Cases SET CustodyRootRemoteId = N'case-root', CustodyState = N'confirmed', CustodyConfirmedAtUtc = SYSUTCDATETIME() WHERE Id = '{caseId:D}'");
            var clock = new FilingClock(added.Version.CreatedAtUtc + PendingCustodyRetryPolicy.InlineFilingGrace + TimeSpan.FromMinutes(1));
            var filing = new ReconcilePendingArtifactCustody(
                factory, content, services.GetRequiredService<IIntakeArtifactStore>(), clock);
            Assert.Equal(1, (await filing.ExecuteAsync(1, token)).Confirmed);
            Assert.Equal(report, Assert.Single(await reports.ListAsync(1, token)));
            Assert.True(await reports.RecordAsync(report, reading, token));
            Assert.Empty(await reports.ListAsync(1, token));
            Assert.False(await MissingAsync());
            await using var verify = await database.CreateContextAsync();
            Assert.Single(await verify.CaseWorkflowEvents
                .Where(item => item.CaseId == caseId && item.EventType == "original_report_recorded").ToArrayAsync());

            async Task<bool> MissingAsync()
            {
                var readiness = await services.GetRequiredService<ICaseReadinessQueries>().GetAsync([caseId], token);
                return readiness[caseId].Lacks(CaseReadinessItemKey.OriginalReport);
            }
        });

    private sealed class FilingClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// A Garage authorisation and invoice Audit's report prints from its
    /// Repair invoice, so marking that file as an original report stales it.
    /// </summary>
    [Fact]
    public Task MarkingTheRepairInvoiceStalesTheReport() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SetAuditWorkflowAsync(database, caseId, PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        var invoice = await SeedCurrentDocumentAsync(
            database, caseId, 0, "repair-invoice.pdf", role: DocumentSemanticRole.RepairInvoice);
        var generationId = await SeedCurrentGenerationAsync(database, caseId);

        await MarkReportAsync(database, caseId, invoice, new(OriginalReportReadState.NotRecognised));

        await using var verification = await database.CreateContextAsync();
        Assert.Equal(nameof(CaseReportGenerationState.Stale), await verification.Set<CaseReportGenerationEntity>()
            .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
    });

    /// <summary>
    /// Only an Audit of an original engineer's report takes its mileage and
    /// its Inspection date from its first marked report. On any other Case,
    /// a Garage authorisation and invoice Audit included, the report informs.
    /// </summary>
    [Theory]
    [InlineData("audit", PrincipalAuditWorkflowPolicy.OriginalEngineerReportCode, true)]
    [InlineData("audit", PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode, false)]
    [InlineData("inspection", PrincipalAuditWorkflowPolicy.OriginalEngineerReportCode, false)]
    public Task OnlyAnEngineersReportAuditsFirstReportFillsMileageAndInspectionDate(
        string caseType, string auditWorkflow, bool fills) => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, caseType);
        await SetAuditWorkflowAsync(database, caseId, auditWorkflow);
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");

        await MarkReportAsync(database, caseId, report, Read(ConnexusReading));

        Assert.Equal(fills ? "2026-03-09" : null, await InspectionDateAsync(database, caseId));
        await using var verification = await database.CreateContextAsync();
        Assert.Equal(fills, await verification.CaseDataFields.AnyAsync(
            item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage));
    });

    /// <summary>
    /// A garage Audit's marked report is its Case list row's original firm and
    /// outcome, as any standalone Audit's first marked report is.
    /// </summary>
    [Fact]
    public Task AGarageAuditsMarkedReportIsItsOriginalFirmAndOutcomeOnTheCaseList() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SetAuditWorkflowAsync(database, caseId, PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        await MarkReportAsync(database, caseId, report, Read(ConnexusReading));

        await using var scope = database.CreateAsyncScope();
        var list = await scope.ServiceProvider.GetRequiredService<GetCaseList>().ExecuteAsync(
            new(
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                null, null, IncludeTriage: false, ["original.firm", "original.outcome"]),
            CancellationToken.None);

        var row = Assert.Single(list.Rows, item => item.Record.CaseId == caseId);
        Assert.Equal("Connexus Vehicle Assessors", CaseListPolicy.OriginalFirm(row));
        Assert.Equal("Repairable", CaseListPolicy.OriginalOutcome(row));
    });

    /// <summary>
    /// A new version of a marked report is another report, marked after the
    /// rest, whatever it is filed as: the next marked report's details and its
    /// date are the Audit's then, never over a date staff set, and the new
    /// version's mileage is not.
    /// </summary>
    [Theory]
    [InlineData(DocumentSemanticRole.AuditReport, false)]
    [InlineData(DocumentSemanticRole.AuditReport, true)]
    [InlineData(DocumentSemanticRole.Other, false)]
    [InlineData(DocumentSemanticRole.Other, true)]
    public Task ANewVersionOfTheFirstReportGivesUpItsPlace(DocumentSemanticRole filedAs, bool staffSetTheDate) =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            var sourceIdentity = $"replaced-report:{Guid.NewGuid():N}";
            var first = (await AddReportAsync(
                database, caseId, ConnexusReading, sourceIdentity: sourceIdentity)).Occurrence.Id;
            var second = await SeedCurrentDocumentAsync(database, caseId, 5, "laird-report.pdf");
            await MarkReportAsync(database, caseId, second, Read(LairdReading));
            Assert.Equal("2026-03-09", await InspectionDateAsync(database, caseId));
            if (staffSetTheDate)
            {
                await SetStaffInspectionDateAsync(database, caseId, "2026-02-01");
            }
            var newVersion = ConnexusReading with
            {
                Assessor = "Montgomery Assessors", ReportDate = "2026-05-20", Mileage = 41000
            };

            var replacing = (await AddReportAsync(
                database, caseId, newVersion,
                sourceIdentity: sourceIdentity, role: filedAs, text: "%PDF its new version")).Occurrence.Id;

            AssertDetails(LairdReading, await DetailCellsAsync(database, caseId));
            AssertDetails(ConnexusReading, await ReportValuesAsync(database, first));
            Assert.Equal(staffSetTheDate ? "2026-02-01" : "2026-04-12", await InspectionDateAsync(database, caseId));
            await using (var context = await database.CreateContextAsync())
            {
                Assert.Equal("28136", await context.CaseDataFields
                    .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage)
                    .Select(item => item.Value).SingleAsync());
            }
            var replacingRows = await ReportValuesAsync(database, replacing);
            if (filedAs == DocumentSemanticRole.AuditReport)
            {
                AssertDetails(newVersion, replacingRows);
            }
            else
            {
                Assert.Empty(replacingRows);
            }
        });

    /// <summary>
    /// The Worker reads a report marked before its figures were kept: the
    /// figures are recorded with it, and the Case's four cells, its version
    /// and its Inspection date stay. It is read once. It runs as the Worker's
    /// own database role.
    /// </summary>
    [Fact]
    public Task AReportMarkedBeforeFiguresKeepsItsFourValuesAndGainsFigures() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        await SeedUnfiledIntakeReportAsync(database, caseId);
        await using (var context = await database.CreateContextAsync())
        {
            (await context.Cases.SingleAsync(item => item.Id == caseId)).CustodyState = "confirmed";
            await context.SaveChangesAsync();
        }
        var report = await SeedCurrentDocumentAsync(
            database, caseId, 0, "connexus-report.pdf",
            role: DocumentSemanticRole.AuditReport, source: DocumentSource.Intake);
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_report_worker] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_report_worker];
            """);

        await database.AsDatabaseUserAsync("pegasus_test_report_worker", async connection =>
        {
            var reports = new EfUnreadOriginalReports(new ConnectedContextFactory(connection), TimeProvider.System);
            var unread = Assert.Single(await reports.ListAsync(10, CancellationToken.None));
            Assert.Equal(report, unread.OccurrenceId);
            Assert.True(await reports.RecordAsync(
                unread, Read(ConnexusReading with { Assessor = "Another Assessor" }), CancellationToken.None));
            Assert.Empty(await reports.ListAsync(10, CancellationToken.None));
            Assert.False(await reports.RecordAsync(unread, Read(LairdReading), CancellationToken.None));
        });

        AssertDetails(ConnexusReading, await DetailCellsAsync(database, caseId));
        var rows = await ReportValuesAsync(database, report);
        Assert.Equal("6143.90", Assert.Single(rows).Value);
        Assert.Null(await InspectionDateAsync(database, caseId));
        await using var verification = await database.CreateContextAsync();
        Assert.Equal(0, await verification.CaseWorkflows
            .Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync());
    });

    /// <summary>
    /// A scan marked before its text was read is listed as soon as a reading
    /// of the same bytes has its text, whenever that finished.
    /// </summary>
    [Fact]
    public Task AScanIsReadWheneverItsOcrFinishes() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "inspection");
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "scanned-report.pdf");
        await MarkReportAsync(database, caseId, report, new(OriginalReportReadState.AwaitingOcr));
        var reports = UnreadReports(database);

        Assert.Empty(await reports.ListAsync(10, CancellationToken.None));

        await SeedCompletedOcrAsync(database, caseId, new string('A', 64));
        var unread = Assert.Single(await reports.ListAsync(10, CancellationToken.None));
        Assert.Equal(report, unread.OccurrenceId);
        Assert.True(await reports.RecordAsync(unread, Read(ConnexusReading), CancellationToken.None));

        AssertDetails(ConnexusReading, await ReportValuesAsync(database, report));
        Assert.Empty(await DetailCellsAsync(database, caseId));
        Assert.Equal(OriginalReportReadState.Read, (await OccurrenceAsync(database, report)).OriginalReportReadState);
    });

    /// <summary>
    /// The Worker's reading never fills a value staff typed or cleared, and
    /// records nothing for a report that was unmarked while it was read.
    /// </summary>
    [Fact]
    public Task AClearedFigureIsNotFilledAgain() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database);
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var unmarked = await SeedCurrentDocumentAsync(database, caseId, 1, "unmarked-report.pdf");
        await MarkReportAsync(database, caseId, report, OriginalReportRead.FailedForNow);
        await MarkReportAsync(database, caseId, unmarked, OriginalReportRead.FailedForNow);
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var (path, value) in new[]
            {
                (OriginalReportFields.RepairCostIncVat, (string?)null),
                (AssessmentVocabulary.OriginalReportAssessor, "Typed by staff")
            })
            {
                context.OriginalReportValues.Add(new()
                {
                    OccurrenceId = report,
                    FieldPath = path,
                    Value = value,
                    RecordedByKind = nameof(ActorKind.Staff),
                    RecordedBy = "staff-engineer",
                    RecordedAtUtc = DateTimeOffset.UtcNow
                });
            }
            await context.SaveChangesAsync();
        }
        var reports = UnreadReports(database);
        var unread = await reports.ListAsync(10, CancellationToken.None);
        Assert.Equal(2, unread.Count);
        await ChangeTypeAsync(database, caseId, unmarked, DocumentSemanticRole.Other);

        foreach (var item in unread)
        {
            Assert.Equal(
                item.OccurrenceId == report,
                await reports.RecordAsync(item, Read(ConnexusReading), CancellationToken.None));
        }

        var rows = await ReportValuesAsync(database, report);
        Assert.Null(rows[OriginalReportFields.RepairCostIncVat]);
        AssertDetails(ConnexusReading with { Assessor = "Typed by staff" }, rows);
        Assert.Empty(await ReportValuesAsync(database, unmarked));
    });

    /// <summary>
    /// The printed adjustments are one set: a later reading of the report
    /// replaces them all, two of one amount kept apart by their place.
    /// </summary>
    [Fact]
    public Task AReadReplacesTheAdjustmentsAsASet() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database);
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        await MarkReportAsync(database, caseId, report, OriginalReportRead.FailedForNow);
        await using (var context = await database.CreateContextAsync())
        {
            for (var position = 0; position < 3; position++)
            {
                context.OriginalReportValues.Add(new()
                {
                    OccurrenceId = report,
                    FieldPath = OriginalReportFields.ValuationAdjustment,
                    Position = position,
                    Value = "999.00",
                    Label = "Earlier reading",
                    RecordedByKind = nameof(ActorKind.Automation),
                    RecordedBy = OriginalReportPrefillPolicy.RecorderId,
                    RecordedAtUtc = DateTimeOffset.UtcNow
                });
            }
            await context.SaveChangesAsync();
        }
        var reports = UnreadReports(database);

        Assert.True(await reports.RecordAsync(
            Assert.Single(await reports.ListAsync(10, CancellationToken.None)),
            Read(ConnexusReading with
            {
                Figures =
                [
                    new(OriginalReportFields.ValuationAdjustment, 0, "100.00", "High mileage"),
                    new(OriginalReportFields.ValuationAdjustment, 1, "100.00", "Condition")
                ]
            }),
            CancellationToken.None));

        await using var verification = await database.CreateContextAsync();
        var adjustments = await verification.OriginalReportValues
            .Where(item => item.OccurrenceId == report && item.FieldPath == OriginalReportFields.ValuationAdjustment)
            .OrderBy(item => item.Position)
            .ToArrayAsync();
        Assert.Collection(
            adjustments,
            item => Assert.Equal(("100.00", "High mileage"), (item.Value, item.Label)),
            item => Assert.Equal(("100.00", "Condition"), (item.Value, item.Label)));
    });

    [Fact]
    public Task AnInspectionReadsItsLiveProfileAndOnlyTheFirstMarkForTheAuditPrompt() =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database);
            var later = await SeedCurrentDocumentAsync(database, caseId, 0, "total-loss.pdf");
            var first = await SeedCurrentDocumentAsync(database, caseId, 1, "repairable.pdf");
            await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
            await MarkReportAsync(database, caseId, later, Read(LairdReading));
            await using var db = await database.CreateContextAsync();
            // The outcomes are read only for a Case that can have an Audit, which needs its Engineer.
            await db.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(
                set => set.SetProperty(item => item.AssignedEngineerId, Guid.NewGuid()));
            await using var scope = database.CreateAsyncScope();
            var queries = scope.ServiceProvider.GetRequiredService<ICaseQueryStore>();
            var initial = await FrameAsync();
            Assert.Equal(CreateAuditPrompt.Always, initial.CreateAuditPrompt);
            Assert.True(AuditPolicy.TakesAuditStep(initial));

            var profile = await db.Cases.Where(item => item.Id == caseId)
                .Select(item => item.Principal.WorkflowProfile).SingleAsync();
            profile.CreateAuditPrompt = CreateAuditPrompts.OnTotalLoss;
            profile.Version++;
            await db.SaveChangesAsync();
            var changed = await FrameAsync();
            Assert.Equal(initial.Workflow.State, changed.Workflow.State);
            Assert.Equal(initial.Workflow.Version, changed.Workflow.Version);
            Assert.Equal("repairable", changed.PrimaryOriginalReportOutcome);
            Assert.False(AuditPolicy.TakesAuditStep(changed));

            await RemoveReportAsync(database, caseId, first);
            var promoted = await FrameAsync();
            Assert.Equal("total_loss", promoted.PrimaryOriginalReportOutcome);
            Assert.True(AuditPolicy.TakesAuditStep(promoted));
            profile.CreateAuditPrompt = CreateAuditPrompts.Never;
            profile.Version++;
            await db.SaveChangesAsync();
            Assert.False(AuditPolicy.TakesAuditStep(await FrameAsync()));

            async Task<CaseSectionFrame> FrameAsync() =>
                Assert.IsType<CaseSectionFrame>(await queries.GetSectionFrameAsync(caseId, default));
        });

    /// <summary>
    /// The box reads every marked report in mark order, each with its own
    /// values, the first one's four details among them, and never a file that
    /// is not marked.
    /// </summary>
    [Fact]
    public Task TheBoxReadsEachMarkedReportInMarkOrder() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var second = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");
        var scan = await SeedCurrentDocumentAsync(database, caseId, 2, "scan.pdf");
        await SeedCurrentDocumentAsync(database, caseId, 3, "letter.pdf");
        await MarkReportAsync(database, caseId, second, Read(LairdReading with
        {
            Figures = [.. LairdReading.Figures, new(OriginalReportFields.ValuationAdjustment, 0, "100.00", "High mileage")]
        }));
        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
        await MarkReportAsync(database, caseId, scan, new(OriginalReportReadState.Unreadable));
        await using var scope = database.CreateAsyncScope();

        var reports = await scope.ServiceProvider.GetRequiredService<IMarkedOriginalReportQueries>()
            .ListAsync(caseId, CancellationToken.None);

        Assert.Collection(
            reports,
            report =>
            {
                Assert.Equal((second, "laird-report.pdf"), (report.OccurrenceId, report.FileName));
                Assert.Equal("Laird Assessors", report.Value(AssessmentVocabulary.OriginalReportAssessor));
                Assert.Equal("2150.00", report.Value(OriginalReportFields.RepairCostIncVat));
                Assert.Equal(new OriginalReportAdjustment("High mileage", "100.00"), Assert.Single(report.Adjustments));
            },
            report =>
            {
                Assert.Equal((first, "connexus-report.pdf"), (report.OccurrenceId, report.FileName));
                Assert.Equal("Connexus Vehicle Assessors", report.Value(AssessmentVocabulary.OriginalReportAssessor));
                Assert.Empty(report.Adjustments);
            },
            report =>
            {
                Assert.Equal(scan, report.OccurrenceId);
                Assert.True(report.CouldNotBeRead);
            });
    });

    /// <summary>
    /// A report removed while the box reads its values leaves every report
    /// with its own: the details that moved to the next report are never read
    /// as the removed one's.
    /// </summary>
    [Fact]
    public Task AReportRemovedWhileTheBoxReadsMixesNoValues() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var second = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");
        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
        await MarkReportAsync(database, caseId, second, Read(LairdReading));
        var contexts = new InterruptedContextFactory(
            database.ConnectionString, "[CaseAssessmentFields]", () => RemoveReportAsync(database, caseId, first));

        var reports = await new EfMarkedOriginalReportQueries(contexts).ListAsync(caseId, CancellationToken.None);

        Assert.True(contexts.WasInterrupted);
        var report = Assert.Single(reports);
        Assert.Equal((second, "laird-report.pdf"), (report.OccurrenceId, report.FileName));
        AssertDetails(LairdReading, report.Values.ToDictionary(item => item.Key, item => (string?)item.Value));
        Assert.Equal("2150.00", report.Value(OriginalReportFields.RepairCostIncVat));
    });

    /// <summary>
    /// A Case save writes the changed values of the report it names, each in
    /// its one home, and one history line. The same request replays; the same
    /// key with another amount is refused, and so is a report unmarked since
    /// the page opened.
    /// </summary>
    [Fact]
    public Task ASaveNamesItsOriginalReport() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database, "audit");
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        var second = await SeedCurrentDocumentAsync(database, caseId, 1, "laird-report.pdf");
        await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
        await MarkReportAsync(database, caseId, second, Read(LairdReading));
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>();

        var request = await SaveReportRequestAsync(
            database, scope.ServiceProvider, caseId, actor, second,
            (AssessmentVocabulary.OriginalReportAssessor, "Corrected Assessors"),
            (OriginalReportFields.RepairCostIncVat, "2200"));
        var saved = await store.SaveAsync(request, CancellationToken.None);
        var replay = await store.SaveAsync(request, CancellationToken.None);

        Assert.False(saved.WasReplay);
        Assert.True(replay.WasReplay);
        Assert.Equal(saved.Version, replay.Version);
        await Assert.ThrowsAsync<CaseOperationConflictException>(() => store.SaveAsync(
            request with
            {
                OriginalReport = new(second, new Dictionary<string, string?> { [OriginalReportFields.RepairCostIncVat] = "2300" })
            },
            CancellationToken.None));
        var rows = await ReportValuesAsync(database, second);
        Assert.Equal("Corrected Assessors", rows[AssessmentVocabulary.OriginalReportAssessor]);
        Assert.Equal("2200.00", rows[OriginalReportFields.RepairCostIncVat]);
        Assert.DoesNotContain(OriginalReportFields.LabourRate, rows.Keys);
        AssertDetails(ConnexusReading, await DetailCellsAsync(database, caseId));
        await using (var verification = await database.CreateContextAsync())
        {
            var history = await verification.CaseWorkflowEvents.SingleAsync(
                item => item.CaseId == caseId && item.EventType == "case_workspace_saved");
            Assert.Equal("Assessor, Repair cost inc vat", history.Reason);
        }

        await ChangeTypeAsync(database, caseId, second, DocumentSemanticRole.Other);
        var late = await SaveReportRequestAsync(
            database, scope.ServiceProvider, caseId, actor, second,
            (OriginalReportFields.RepairCostIncVat, "1.00"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(late, CancellationToken.None));
        Assert.Equal("2200.00", (await ReportValuesAsync(database, second))[OriginalReportFields.RepairCostIncVat]);
    });

    /// <summary>
    /// A save writes only the values it names: a figure it does not name stays,
    /// and one staff empty stays empty.
    /// </summary>
    [Fact]
    public Task ASaveWritesOnlyTheReportsValuesItNames() => WithDatabaseAsync(async database =>
    {
        var caseId = await SeedCaseAsync(database);
        await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
        var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
        await MarkReportAsync(database, caseId, report, Read(ConnexusReading));
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            await SaveReportRequestAsync(
                database, scope.ServiceProvider, caseId, actor, report,
                (AssessmentVocabulary.OriginalReportOutcome, null)),
            CancellationToken.None);

        var rows = await ReportValuesAsync(database, report);
        Assert.Equal("6143.90", rows[OriginalReportFields.RepairCostIncVat]);
        Assert.Null(rows[AssessmentVocabulary.OriginalReportOutcome]);
        Assert.Contains(AssessmentVocabulary.OriginalReportOutcome, rows.Keys);
    });

    /// <summary>
    /// Correcting the first report's date moves the Audit's Inspection date
    /// and stales its report; a date staff set stays.
    /// </summary>
    [Theory]
    [InlineData(false, "2026-03-11")]
    [InlineData(true, "2026-02-01")]
    public Task CorrectingTheFirstReportsDateMovesTheInspectionDate(bool staffSetADate, string expected) =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            var report = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
            await MarkReportAsync(database, caseId, report, Read(ConnexusReading));
            if (staffSetADate)
            {
                await SetStaffInspectionDateAsync(database, caseId, expected);
            }
            var generationId = await SeedCurrentGenerationAsync(database, caseId);
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            await using var scope = database.CreateAsyncScope();

            var saved = await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                await SaveReportRequestAsync(
                    database, scope.ServiceProvider, caseId, actor, report,
                    (AssessmentVocabulary.OriginalReportDate, "2026-03-11")),
                CancellationToken.None);

            Assert.Equal(expected, await InspectionDateAsync(database, caseId));
            Assert.Equal("2026-03-11", saved.Assessment.Field(AssessmentVocabulary.OriginalReportDate)?.Value);
            Assert.Equal("2026-03-11", (await DetailCellsAsync(database, caseId))[AssessmentVocabulary.OriginalReportDate]);
            await using var verification = await database.CreateContextAsync();
            Assert.Equal(
                staffSetADate ? nameof(CaseReportGenerationState.Confirmed) : nameof(CaseReportGenerationState.Stale),
                await verification.Set<CaseReportGenerationEntity>()
                    .Where(item => item.Id == generationId).Select(item => item.State).SingleAsync());
        });

    /// <summary>
    /// A mileage staff type in kilometres stays with its own report: another
    /// marked report's and the Case's own odometer are as they were.
    /// </summary>
    [Fact]
    public Task AReportsMileageInKilometresIsItsOwn() =>
        WithDatabaseAsync(async database =>
        {
            var caseId = await SeedCaseAsync(database, "audit");
            await SeedCompleteButForMileageAsync(database, caseId, instructionMileage: null);
            var first = await SeedCurrentDocumentAsync(database, caseId, 0, "connexus-report.pdf");
            var second = await SeedCurrentDocumentAsync(database, caseId, 1, "scan.pdf");
            await MarkReportAsync(database, caseId, first, Read(ConnexusReading));
            await MarkReportAsync(database, caseId, second, new(OriginalReportReadState.Unreadable));
            var odometer = await OdometerAsync();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            await using var scope = database.CreateAsyncScope();

            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                await SaveReportRequestAsync(
                    database, scope.ServiceProvider, caseId, actor, second,
                    (OriginalReportFields.Mileage, "30500"),
                    (OriginalReportFields.MileageUnit, "kilometres")),
                CancellationToken.None);

            var reports = await scope.ServiceProvider.GetRequiredService<IMarkedOriginalReportQueries>()
                .ListAsync(caseId, CancellationToken.None);
            Assert.Equal([first, second], reports.Select(report => report.OccurrenceId));
            Assert.Equal("30500", reports[1].Value(OriginalReportFields.Mileage));
            Assert.Equal("kilometres", reports[1].Value(OriginalReportFields.MileageUnit));
            Assert.NotEqual("30500", reports[0].Value(OriginalReportFields.Mileage));
            Assert.NotEqual("kilometres", reports[0].Value(OriginalReportFields.MileageUnit));
            Assert.Equal(odometer, await OdometerAsync());

            async Task<string[]> OdometerAsync()
            {
                await using var context = await database.CreateContextAsync();
                return await context.CaseDataFields
                    .Where(item => item.WorkId == caseId
                        && (item.FieldName == CaseDataFieldNames.VehicleMileage
                            || item.FieldName == CaseDataFieldNames.VehicleMileageUnit))
                    .OrderBy(item => item.FieldName)
                    .ThenBy(item => item.ValueKind)
                    .Select(item => item.FieldName + "=" + item.Value)
                    .ToArrayAsync();
            }
        });

    private static readonly OriginalReportReading ConnexusReading = new(
        new string('a', 64), "Connexus Vehicle Assessors", "2026-03-09", "unroadworthy", "repairable", false, 28136, "miles")
    {
        Figures = [new(OriginalReportFields.RepairCostIncVat, 0, "6143.90")]
    };

    private static readonly OriginalReportReading LairdReading = new(
        new string('a', 64), "Laird Assessors", "2026-04-12", "roadworthy", "total_loss", false, 30500, "miles")
    {
        Figures = [new(OriginalReportFields.RepairCostIncVat, 0, "2150.00")]
    };

    private static OriginalReportRead Read(OriginalReportReading reading) => new(OriginalReportReadState.Read, reading);

    private static async Task WithDatabaseAsync(Func<LocalDbTestDatabase, Task> act)
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(localArtifactRootFactory: _ => root);
            await act(database);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task MarkReportAsync(
        LocalDbTestDatabase database, Guid caseId, Guid occurrenceId, OriginalReportRead read)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
        await scope.ServiceProvider.GetRequiredService<IMarkAsOriginalReportStore>().MarkAsOriginalReportAsync(
            new(caseId, lease.Version, actor, $"mark-report:{Guid.NewGuid():N}", lease.Token,
                occurrenceId, await VersionIdAsync(database, occurrenceId)),
            read,
            CancellationToken.None);
    }

    private static async Task ChangeTypeAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        Guid occurrenceId,
        DocumentSemanticRole role,
        OriginalReportRead? read = null)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
        await scope.ServiceProvider.GetRequiredService<ISetDocumentTypeStore>().SetDocumentTypeAsync(
            new(caseId, occurrenceId, await VersionIdAsync(database, occurrenceId), role, actor,
                "Filed as the wrong type.", $"change-type:{Guid.NewGuid():N}", lease.Version, lease.Token),
            read,
            CancellationToken.None);
    }

    private static async Task RemoveReportAsync(LocalDbTestDatabase database, Guid caseId, Guid occurrenceId)
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        await using var scope = database.CreateAsyncScope();
        var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
        await scope.ServiceProvider.GetRequiredService<ILogicallyRemoveDocument>().ExecuteAsync(
            new(caseId, occurrenceId, actor, "Filed on the wrong Case.", $"remove-report:{Guid.NewGuid():N}",
                lease.Version, lease.Token),
            CancellationToken.None);
    }

    /// <summary>Adds a file as an original report, read as <paramref name="reading"/>, and replays the add when asked.</summary>
    private static async Task<AddCaseDocumentResult> AddReportAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        OriginalReportReading reading,
        List<AddCaseDocumentResult>? replayed = null,
        string? sourceIdentity = null,
        DocumentSemanticRole role = DocumentSemanticRole.AuditReport,
        string text = "%PDF added original report")
    {
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var content = System.Text.Encoding.UTF8.GetBytes(text);
        var read = role == DocumentSemanticRole.AuditReport
            ? Read(reading with { Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)) })
            : null;
        await using var scope = database.CreateAsyncScope();
        var lease = await ClaimLeaseAsync(database, scope.ServiceProvider, caseId, actor);
        var command = new AddCaseDocumentCommand(
            caseId,
            "connexus-report.pdf",
            "application/pdf",
            content,
            role,
            DocumentSource.StaffUpload,
            sourceIdentity ?? $"added-report:{Guid.NewGuid():N}",
            actor,
            $"add-report:{Guid.NewGuid():N}",
            lease.Version,
            lease.Token);
        var store = scope.ServiceProvider.GetRequiredService<IAddCaseDocumentStore>();
        var added = await store.AddAsync(command, read, CancellationToken.None);
        replayed?.Add(await store.AddAsync(command, read, CancellationToken.None));
        return added;
    }

    private static async Task<SaveCaseWorkspaceRequest> SaveReportRequestAsync(
        LocalDbTestDatabase database,
        IServiceProvider services,
        Guid caseId,
        ActionActor actor,
        Guid occurrenceId,
        params (string Path, string? Value)[] values)
    {
        var lease = await ClaimLeaseAsync(database, services, caseId, actor);
        return new(caseId, lease.Version, actor, $"save-report:{Guid.NewGuid():N}", null, lease.Token)
        {
            OriginalReport = new(
                occurrenceId, values.ToDictionary(value => value.Path, value => value.Value, StringComparer.Ordinal))
        };
    }

    /// <summary>The Inspection date as staff's own correction of the one a report gave.</summary>
    private static async Task SetStaffInspectionDateAsync(LocalDbTestDatabase database, Guid caseId, string value)
    {
        await using var context = await database.CreateContextAsync();
        var date = await context.CaseDataFields.SingleAsync(item =>
            item.WorkId == caseId && item.FieldName == CaseDataFieldNames.InspectionDate);
        date.Value = value;
        date.SourceKind = CaseDataCodes.StaffCorrection;
        await context.SaveChangesAsync();
    }

    private static async Task SetAuditWorkflowAsync(LocalDbTestDatabase database, Guid caseId, string auditWorkflow)
    {
        await using var context = await database.CreateContextAsync();
        (await context.Cases.SingleAsync(item => item.Id == caseId)).AuditWorkflow = auditWorkflow;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// An Audit as acceptance leaves it: the report identified at intake gave
    /// the cells its values, and custody has still to file it.
    /// </summary>
    private static async Task SeedUnfiledIntakeReportAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var seeded = await context.Cases.SingleAsync(item => item.Id == caseId);
        var receiptId = seeded.OriginIntakeReceiptId!.Value;
        var assetId = Guid.NewGuid();
        var evidenceId = Guid.NewGuid();
        var recordedAt = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        context.Add(new IntakeAssetEntity
        {
            Id = assetId,
            IntakeReceiptId = receiptId,
            SourceLabel = "connexus-report.pdf",
            FileName = "connexus-report.pdf",
            MediaType = "application/pdf",
            Kind = "attachment",
            Disposition = "attachment",
            ContentLength = 1,
            ContentHash = new string('a', 64),
            StorageKey = $"intake/{assetId:N}"
        });
        context.Add(new StandaloneAuditEvidenceEntity
        {
            Id = evidenceId,
            IntakeReceiptId = receiptId,
            OriginalReportAssetId = assetId,
            Assessment = "repairable",
            ConfirmedByKind = nameof(ActorKind.SystemWorker),
            ConfirmedBySubjectId = "intake-processing",
            ConfirmedByRolesJson = "[]",
            ConfirmedAtUtc = recordedAt,
            OperationKey = $"standalone-evidence:{evidenceId:N}",
            Reason = "The retained original report states Repairable.",
            RequestHash = new string('3', 64)
        });
        foreach (var (path, value) in Details(ConnexusReading))
        {
            context.CaseAssessmentFields.Add(new()
            {
                WorkId = caseId,
                FieldPath = path,
                Value = value!,
                RecordedByKind = nameof(ActorKind.Automation),
                RecordedBy = OriginalReportPrefillPolicy.RecorderId,
                RecordedAtUtc = recordedAt
            });
        }
        seeded.CustodyState = "pending";
        seeded.StandaloneAuditAssessment = "repairable";
        seeded.StandaloneAuditEvidenceId = evidenceId;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Contexts whose first command that names <paramref name="table"/> waits
    /// for <paramref name="act"/>, made by somebody else, to commit.
    /// </summary>
    private sealed class InterruptedContextFactory(string connectionString, string table, Func<Task> act)
        : DbCommandInterceptor, IDbContextFactory<PegasusDbContext>
    {
        public bool WasInterrupted { get; private set; }

        public PegasusDbContext CreateDbContext() => new(
            new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(connectionString)
                .AddInterceptors(this)
                .Options);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!WasInterrupted && command.CommandText.Contains(table, StringComparison.Ordinal))
            {
                WasInterrupted = true;
                await act();
            }

            return result;
        }
    }

    private static EfUnreadOriginalReports UnreadReports(LocalDbTestDatabase database)
    {
        // The context factory is the host's singleton, so it outlives this scope.
        using var scope = database.CreateAsyncScope();
        return new(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), TimeProvider.System);
    }

    /// <summary>A completed reading of a scan's text, recorded at intake under the hash in capitals.</summary>
    private static async Task SeedCompletedOcrAsync(LocalDbTestDatabase database, Guid caseId, string sourceSha256)
    {
        await using var context = await database.CreateContextAsync();
        var receiptId = (await context.Cases.SingleAsync(item => item.Id == caseId)).OriginIntakeReceiptId!.Value;
        var assetId = Guid.NewGuid();
        context.Add(new IntakeAssetEntity
        {
            Id = assetId,
            IntakeReceiptId = receiptId,
            SourceLabel = "scanned-report.pdf",
            FileName = "scanned-report.pdf",
            MediaType = "application/pdf",
            Kind = "attachment",
            Disposition = "attachment",
            ContentLength = 1,
            ContentHash = sourceSha256,
            StorageKey = $"intake/{assetId:N}"
        });
        context.Add(new IntakeOcrOperationEntity
        {
            Id = Guid.NewGuid(),
            IntakeAssetId = assetId,
            SourceSha256 = sourceSha256,
            QualifiedPagesJson = "[1]",
            OperationKey = $"ocr:{assetId:N}",
            State = "Completed",
            ResultJson = "{}"
        });
        await context.SaveChangesAsync();
    }

    private static (string Path, string? Value)[] Details(OriginalReportReading reading) =>
    [
        (AssessmentVocabulary.OriginalReportAssessor, reading.Assessor),
        (AssessmentVocabulary.OriginalReportDate, reading.ReportDate),
        (AssessmentVocabulary.OriginalReportRoadworthiness, reading.Roadworthiness),
        (AssessmentVocabulary.OriginalReportOutcome, reading.Outcome)
    ];

    private static void AssertDetails(OriginalReportReading expected, Dictionary<string, string?> actual)
    {
        foreach (var (path, value) in Details(expected))
        {
            Assert.Equal(value, actual.GetValueOrDefault(path));
        }
    }

    private static async Task<Dictionary<string, string?>> DetailCellsAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == caseId && item.FieldPath.StartsWith("original_report."))
            .ToDictionaryAsync(item => item.FieldPath, item => (string?)item.Value);
    }

    private static async Task<Dictionary<string, string?>> ReportValuesAsync(LocalDbTestDatabase database, Guid occurrenceId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.OriginalReportValues.AsNoTracking()
            .Where(item => item.OccurrenceId == occurrenceId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
    }

    private static async Task<string?> InspectionDateAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.InspectionDate)
            .Select(item => item.Value)
            .SingleOrDefaultAsync();
    }

    /// <summary>A lease on the Case at the version it has now.</summary>
    private static async Task<CaseEditLease> ClaimLeaseAsync(
        LocalDbTestDatabase database,
        IServiceProvider services,
        Guid caseId,
        ActionActor actor)
    {
        long version;
        await using (var context = await database.CreateContextAsync())
        {
            version = await context.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .Select(item => item.Version)
                .SingleAsync();
        }

        return await services.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new(caseId, version, actor, $"document-type-lease:{Guid.NewGuid():N}"),
            CancellationToken.None);
    }

    /// <summary>The Overview blocker report readiness names over these preparations.</summary>
    internal static IReadOnlyList<string> ImageBlockers(IReadOnlyList<CaseAssetPreparation> preparations) =>
    [
        .. CaseReportReadiness.Evaluate(new CaseReportReadinessInput(
                new CaseAssessmentProjection(
                    Guid.NewGuid(), "QDOS001", 0, CaseLifecycleState.ReportPreparation, null, [], [],
                    new AssessmentCaseOwnedData(
                        null, null, null, null, null, null, "tbc", null, new DateOnly(2031, 5, 6),
                        null, null, null, null)),
                null,
                null,
                [],
                null,
                null,
                preparations,
                new Dictionary<Guid, DocumentVersion>()))
            .Reasons
            .Select(reason => reason.Requirement)
            .Where(requirement => requirement is CaseReportReadiness.OverviewImageRequirement)
    ];

    /// <summary>
    /// Estimate is split into CE estimate and External estimate, and the migration retypes what a database
    /// already holds: the files a Glass's session retained read CE estimate,
    /// every other Estimate reads External estimate, an upload's declared type
    /// follows, and no other type moves. A second run changes nothing.
    /// </summary>
    [Fact]
    public async Task TheEstimateTypeSplitRetypesWhatIsAlreadyFiled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        var glassExport = await SeedCurrentDocumentAsync(database, caseId, 0, "glass-export.xml");
        var imported = await SeedCurrentDocumentAsync(database, caseId, 1, "estimate.pdf");
        var instruction = await SeedCurrentDocumentAsync(database, caseId, 2, "instruction.pdf");
        var glassIdentity = $"glass-estimate:{Guid.NewGuid():D}:xml";
        await using (var context = await database.CreateContextAsync())
        {
            // The enum no longer has the old name, so the rows are put back to
            // it in SQL, as a database migrated before this change holds them.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE [dbo].[DocumentOccurrences] SET [SemanticRole] = N'Estimate', [SourceOccurrenceIdentity] = {glassIdentity} WHERE [Id] = {glassExport}");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE [dbo].[DocumentOccurrences] SET [SemanticRole] = N'Estimate' WHERE [Id] = {imported}");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE [dbo].[IntakeReceipts] SET [DeclaredDocumentType] = N'Estimate' WHERE [Id] IN (SELECT [OriginIntakeReceiptId] FROM [dbo].[Cases] WHERE [Id] = {caseId})");

            await context.Database.ExecuteSqlRawAsync(EstimateDocumentTypes.RetypeSql);
            await context.Database.ExecuteSqlRawAsync(EstimateDocumentTypes.RetypeSql);
        }

        Assert.Equal(DocumentSemanticRole.CeEstimate, (await OccurrenceAsync(database, glassExport)).SemanticRole);
        Assert.Equal(DocumentSemanticRole.ExternalEstimate, (await OccurrenceAsync(database, imported)).SemanticRole);
        Assert.Equal(DocumentSemanticRole.Instruction, (await OccurrenceAsync(database, instruction)).SemanticRole);
        await using var read = await database.CreateContextAsync();
        var receiptId = await read.Set<CaseEntity>().AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.OriginIntakeReceiptId)
            .SingleAsync();
        var declared = await read.Set<IntakeReceiptEntity>().AsNoTracking()
            .Where(receipt => receipt.Id == receiptId)
            .Select(receipt => receipt.DeclaredDocumentType)
            .SingleAsync();
        Assert.Equal(nameof(DocumentSemanticRole.ExternalEstimate), declared);
    }

    private static async Task<DocumentOccurrenceEntity> OccurrenceAsync(LocalDbTestDatabase database, Guid occurrenceId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync(item => item.Id == occurrenceId);
    }

    private static async Task<Guid> SeedCurrentGenerationAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var generationId = Guid.NewGuid();
        context.Add(new CaseReportGenerationEntity
        {
            Id = generationId,
            CaseId = caseId,
            WorkId = caseId,
            CaseVersion = 0,
            SnapshotHash = new string('2', 64),
            SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "seed-generation-current"),
            TemplateVersion = "assessment-report/v1",
            RendererVersion = "renderer/v1",
            State = nameof(CaseReportGenerationState.Confirmed),
            GeneratedAtUtc = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero),
            Version = 1
        });
        await context.SaveChangesAsync();
        return generationId;
    }

    /// <summary>
    /// A replay asserts the audited action, not the current state. The image
    /// the tag was put on can legitimately stop being taggable afterwards — it
    /// is removed, or a new version supersedes it — and the retry of the same
    /// operation key still has to answer with the action it already recorded.
    /// The taggable-image rule ran before the replay check and turned that
    /// retry into a refusal, which is a lost tag for any caller that retries.
    /// </summary>
    [Fact]
    public async Task AnImageTagReplaysAfterTheTaggedVersionStopsBeingTaggable()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
            var lease = await leases.ClaimAsync(
                new(caseId, 0, actor, $"image-tag-lease:{Guid.NewGuid():N}"),
                CancellationToken.None);
            var command = new TagCaseImageCommand(
                caseId,
                occurrenceId,
                ImageTagVocabulary.ThirdPartyId,
                actor,
                $"image-tag:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);
            var tagger = scope.ServiceProvider.GetRequiredService<ITagCaseImage>();
            await tagger.ExecuteAsync(command, CancellationToken.None);

            long taggedVersion;
            await using (var verification = await database.CreateContextAsync())
            {
                taggedVersion = await verification.CaseWorkflows
                    .Where(item => item.CaseId == caseId)
                    .Select(item => item.Version)
                    .SingleAsync();
            }

            // The tagged version stops being taggable: the operator removes the
            // file.
            var removalLease = await leases.ClaimAsync(
                new(caseId, taggedVersion, actor, $"image-removal-lease:{Guid.NewGuid():N}"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILogicallyRemoveDocument>()
                .ExecuteAsync(
                    new(
                        caseId,
                        occurrenceId,
                        actor,
                        "Wrong vehicle — the photograph belongs to another claim.",
                        $"image-removal:{Guid.NewGuid():N}",
                        taggedVersion,
                        removalLease.Token),
                    CancellationToken.None);

            // The exact replay returns, and adds nothing.
            await tagger.ExecuteAsync(command, CancellationToken.None);

            await using var afterReplay = await database.CreateContextAsync();
            Assert.Equal(
                "case_image_tagged",
                await afterReplay.ActionHistory
                    .Where(item => item.CorrelationId == command.OperationKey)
                    .Select(item => item.EventKind)
                    .SingleAsync());

            // A first submission on the same image is still refused: the rule
            // moved behind the replay check, it did not go away.
            var removedVersion = await afterReplay.CaseWorkflows
                .Where(item => item.CaseId == caseId)
                .Select(item => item.Version)
                .SingleAsync();
            var refusedLease = await leases.ClaimAsync(
                new(caseId, removedVersion, actor, $"image-tag-refused-lease:{Guid.NewGuid():N}"),
                CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tagger.ExecuteAsync(
                command with
                {
                    OperationKey = $"image-tag:{Guid.NewGuid():N}",
                    ExpectedCaseVersion = refusedLease.Version,
                    EditLeaseToken = refusedLease.Token
                },
                CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// A tag belongs to the case that holds the image: another case's lease
    /// and version reach nothing, and the vocabulary refuses a second entry
    /// with a name it already has, whatever the casing.
    /// </summary>
    [Fact]
    public async Task ImageTagsRefuseAnotherCaseAndDuplicateVocabularyNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            var occurrenceId = await SeedCurrentImageAsync(database, caseId);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(
                    new(caseId, 0, actor, $"image-tag-lease:{Guid.NewGuid():N}"),
                    CancellationToken.None);

            // The image is reached through the case that holds it: another
            // case's identifier finds no occurrence, whatever it carries.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.ServiceProvider.GetRequiredService<ITagCaseImage>().ExecuteAsync(
                    new(
                        Guid.NewGuid(),
                        occurrenceId,
                        ImageTagVocabulary.ThirdPartyId,
                        actor,
                        $"image-tag-cross:{Guid.NewGuid():N}",
                        lease.Version,
                        lease.Token),
                    CancellationToken.None));

            // This read keeps the vocabulary (#1950), so the Contains after the create proves its eviction.
            var vocabularyReader = scope.ServiceProvider.GetRequiredService<IReadImageTagVocabulary>();
            Assert.DoesNotContain(
                await vocabularyReader.ListAsync(CancellationToken.None),
                tag => tag.Name == "Underside");

            var creator = scope.ServiceProvider.GetRequiredService<ICreateImageTag>();
            var operationKey = $"image-tag-create:{Guid.NewGuid():N}";
            var created = await creator.ExecuteAsync(
                new("Underside", ImageTagColour.Grey, actor, operationKey), CancellationToken.None);
            var replayed = await creator.ExecuteAsync(
                new("Underside", ImageTagColour.Grey, actor, operationKey), CancellationToken.None);

            Assert.False(created.IsReplay);
            Assert.True(replayed.IsReplay);
            Assert.Equal(created.Tag.Id, replayed.Tag.Id);
            Assert.False(created.Tag.IsBuiltIn);
            await Assert.ThrowsAsync<ImageTagNameInUseException>(() => creator.ExecuteAsync(
                new("UNDERSIDE", ImageTagColour.Blue, actor, $"image-tag-create:{Guid.NewGuid():N}"),
                CancellationToken.None));

            var vocabulary = await vocabularyReader.ListAsync(CancellationToken.None);
            string[] builtIn = ["Close-up", "Overview", "Reflection", "Third party"];
            Assert.Equal(
                builtIn,
                vocabulary.Where(tag => tag.IsBuiltIn).Select(tag => tag.Name).OrderBy(name => name, StringComparer.Ordinal));
            Assert.Contains(vocabulary, tag => tag.Id == created.Tag.Id);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CancelledContentWriteLeavesNoImmutableDestinationAndRetrySucceeds()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalDocumentContentStore(root);
            var caseId = Guid.NewGuid();
            var versionId = Guid.NewGuid();
            var content = "complete managed document content"u8.ToArray();
            var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            using var cancellationSource = new CancellationTokenSource();
            cancellationSource.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.StoreAsync(
                    caseId,
                    "QDOS001",
                    versionId,
                    content,
                    sha256,
                    cancellationSource.Token));

            var directory = Path.Combine(
                root,
                "cases",
                "QDOS001",
                "managed",
                versionId.ToString("N"));
            Assert.False(File.Exists(Path.Combine(directory, "content")));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));

            await store.StoreAsync(
                caseId,
                "QDOS001",
                versionId,
                content,
                sha256,
                CancellationToken.None);

            await using var retained = await store.OpenReadAsync(
                caseId,
                "QDOS001",
                versionId,
                sha256,
                content.LongLength,
                CancellationToken.None);
            using var copy = new MemoryStream();
            await retained.CopyToAsync(copy);
            Assert.Equal(content, copy.ToArray());
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FailedDatabaseSaveRollsBackCaseAndRemovesUnreferencedContent()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        var interceptor = new FailNextDocumentSaveInterceptor();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                configureDatabase: options => options.AddInterceptors(interceptor),
                localArtifactRootFactory: _ => root);
            var caseId = await SeedCaseAsync(database);
            await using var scope = database.CreateAsyncScope();
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>()
                .ClaimAsync(
                    new(
                        caseId,
                        ExpectedVersion: 0,
                        actor,
                        $"document-add-lease:{Guid.NewGuid():N}"),
                    CancellationToken.None);
            var command = new AddCaseDocumentCommand(
                caseId,
                "evidence.txt",
                "text/plain",
                "retained evidence"u8.ToArray(),
                DocumentSemanticRole.Other,
                DocumentSource.StaffUpload,
                $"durability:{Guid.NewGuid():N}",
                actor,
                $"document-add:{Guid.NewGuid():N}",
                lease.Version,
                lease.Token);
            var addDocument = scope.ServiceProvider.GetRequiredService<IAddCaseDocument>();
            interceptor.FailNextDocumentSave();

            await Assert.ThrowsAsync<DbUpdateException>(() =>
                addDocument.ExecuteAsync(command, CancellationToken.None));

            var managedDirectory = Path.Combine(
                root,
                "custody",
                "cases",
                "QDOS001",
                "managed");
            Assert.Empty(Directory.EnumerateFiles(
                managedDirectory,
                "content",
                SearchOption.AllDirectories));
            await using (var context = await database.CreateContextAsync())
            {
                Assert.Empty(await context.Set<DocumentVersionEntity>().ToArrayAsync());
                Assert.Equal(
                    3,
                    await context.Set<CaseEntity>()
                        .Where(value => value.Id == caseId)
                        .Select(value => value.Version)
                        .SingleAsync());
                Assert.Equal(
                    0,
                    await context.CaseWorkflows
                        .Where(value => value.CaseId == caseId)
                        .Select(value => value.Version)
                        .SingleAsync());
            }

            var added = await addDocument.ExecuteAsync(command, CancellationToken.None);

            Assert.False(added.IsReplay);
            Assert.Single(Directory.EnumerateFiles(
                managedDirectory,
                "content",
                SearchOption.AllDirectories));
            await using (var context = await database.CreateContextAsync())
            {
                Assert.Equal(
                    1,
                    await context.CaseWorkflows
                        .Where(value => value.CaseId == caseId)
                        .Select(value => value.Version)
                        .SingleAsync());
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>
    /// The Advert Evidence Pack and a screenshot of a submission are
    /// addressed to the Case's market-research subfolder, for the write and
    /// for the read back, and the report to the Case's own folder. What is in
    /// the subfolder is no document of the Case's list and no source of its
    /// report.
    /// </summary>
    [Fact]
    public async Task ASubmissionsPackAndScreenshotAreWrittenAndReadThroughTheSubfolderAndAreNotTheCasesDocuments()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.IntegrationTests",
            Guid.NewGuid().ToString("N"));
        try
        {
            await SubmitAndReadThroughTheSubfolderAsync(root);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task SubmitAndReadThroughTheSubfolderAsync(string root)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var factory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var content = new ManagedOnlyDocumentContentStore(new LocalDocumentContentStore(root));
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
        var record = new MarketResearchRecord(
            MarketResearchSubmissionPolicy.SchemaVersion,
            null,
            null,
            null,
            null,
            42000,
            null,
            null,
            null,
            [
                new MarketResearchRecordAdvert(
                    1, "search", null, null, null, null, null, 9800m, null, "Close match.", true, 90, null, ["advert-1.jpg"], null)
            ],
            new MarketResearchRecordValue(1, null, null, null, null, null, 9900m, "average", null),
            "pack.pdf");
        var command = new SubmitMarketResearchCommand(
            caseId,
            actor,
            "mcp:durability-research",
            MarketResearchReview.Accepted,
            new DateOnly(2031, 5, 1),
            record,
            [
                new(Guid.NewGuid(), "report.pdf", "application/pdf", MarketResearchFileKind.Report),
                new(Guid.NewGuid(), "pack.pdf", "application/pdf", MarketResearchFileKind.EvidencePack),
                new(Guid.NewGuid(), "advert-1.jpg", "image/jpeg", MarketResearchFileKind.Screenshot)
            ],
            "staff:durability");
        MarketResearchSubmissionPolicy.Validate(command);
        var recordJson = MarketResearchSubmissionPolicy.RecordJson(record);
        var screenshotBytes = "advert screenshot"u8.ToArray();

        var submission = await new EfMarketResearchSubmissionStore(factory, content, TimeProvider.System).SubmitAsync(
            new(
                command,
                MarketResearchSubmissionPolicy.InputHash(command, recordJson),
                recordJson,
                ["market valuation evidence"u8.ToArray(), "advert evidence pack"u8.ToArray(), screenshotBytes]),
            CancellationToken.None);

        const string subfolder = "case-root-id/market-research";
        Assert.Equal(
            "report.pdf=case-root-id pack.pdf=" + subfolder + " advert-1.jpg=" + subfolder,
            string.Join(' ', submission.Files.Select(file =>
                $"{file.FileName}={content.Addresses.Single(address => address.VersionId == file.VersionId).CaseRootRemoteId}")));

        // The read back goes through the subfolder too.
        var screenshot = submission.Files.Single(file => file.Kind == MarketResearchFileKind.Screenshot);
        IDownloadCaseDocument download = new EfDocumentCustodyStore(
            factory,
            content,
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));
        await using (var downloaded = await download.ExecuteAsync(
            new(caseId, screenshot.OccurrenceId, screenshot.VersionId, actor, $"download:{Guid.NewGuid():N}"),
            CancellationToken.None))
        {
            Assert.NotNull(downloaded);
            using var copy = new MemoryStream();
            await downloaded!.Content.CopyToAsync(copy);
            Assert.Equal(screenshotBytes, copy.ToArray());
        }
        Assert.Equal(subfolder, Assert.Single(content.ReadAddresses).CaseRootRemoteId);

        // The Documents list and the report's sources hold the report alone.
        var listed = await services.GetRequiredService<ICaseDocumentQueries>().ListAsync(caseId, CancellationToken.None);
        Assert.Equal("report.pdf", Assert.Single(listed.SelectMany(document => document.Versions)).FileName);
        await using var context = await database.CreateContextAsync();
        Assert.Equal(subfolder, await context.Cases
            .Where(value => value.Id == caseId)
            .Select(value => value.MarketResearchCustodyRemoteId)
            .SingleAsync());
        Assert.Equal(
            "report.pdf",
            Assert.Single(await EfAssessmentReportProjectionSource.ConfirmedDocumentsAsync(
                context, caseId, CancellationToken.None)).FileName);
        Assert.Equal(
            2,
            await context.Set<CaseDocumentEntity>().CountAsync(document =>
                document.CaseId == caseId && document.CustodySubfolder == CaseCustodyFolders.MarketResearch));
    }

    /// <summary>
    /// What each listed Case is missing reads its documents by
    /// type: a Garage authorisation and invoice Audit has its External
    /// estimate only when one is filed and not generated, an original-report
    /// Audit has its report only when one of that type is filed, another
    /// Case's or another type's document counts for nothing, and a Case that
    /// does not exist is left out (#2674).
    /// </summary>
    [Fact]
    public async Task WhatCasesAreMissingReadsEachCasesDocumentsByType()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var estimated = await SeedCaseAsync(database, "audit", sequence: 11);
        var generatedEstimate = await SeedCaseAsync(database, "audit", sequence: 12);
        var reported = await SeedCaseAsync(database, "audit", sequence: 13);
        var unreported = await SeedCaseAsync(database, "audit", sequence: 14);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Cases.Where(item => item.Id == estimated || item.Id == generatedEstimate)
                .ExecuteUpdateAsync(update => update.SetProperty(
                    item => item.AuditWorkflow, PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode));
        }
        await SeedCurrentDocumentAsync(database, estimated, 0, "estimate.pdf", role: DocumentSemanticRole.ExternalEstimate);
        await SeedCurrentDocumentAsync(
            database, generatedEstimate, 0, "estimate.pdf",
            role: DocumentSemanticRole.ExternalEstimate, source: DocumentSource.Generated);
        await SeedCurrentDocumentAsync(database, reported, 0, "audit-report.pdf", role: DocumentSemanticRole.AuditReport);
        await SeedCurrentDocumentAsync(database, unreported, 0, "instruction.pdf");
        await SeedCurrentDocumentAsync(database, unreported, 1, "estimate.pdf", role: DocumentSemanticRole.ExternalEstimate);

        IReadOnlyDictionary<Guid, CaseReadinessEvaluation> readiness;
        await using (var scope = database.CreateAsyncScope())
        {
            readiness = await scope.ServiceProvider.GetRequiredService<ICaseReadinessQueries>().GetAsync(
                [estimated, generatedEstimate, reported, unreported, Guid.NewGuid()], CancellationToken.None);
        }

        Assert.Equal(
            new[] { estimated, generatedEstimate, reported, unreported }.Order(),
            readiness.Keys.Order());
        Assert.False(readiness[estimated].Lacks(CaseReadinessItemKey.ExternalEstimate));
        Assert.True(readiness[generatedEstimate].Lacks(CaseReadinessItemKey.ExternalEstimate));
        Assert.False(readiness[reported].Lacks(CaseReadinessItemKey.OriginalReport));
        Assert.True(readiness[unreported].Lacks(CaseReadinessItemKey.OriginalReport));
    }

    private static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database,
        string caseType = "inspection",
        int sequence = 1)
    {
        await using var context = await database.CreateContextAsync();
        var seeded = await SeededPrincipals.QdosAsync(context);
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var occurredAtUtc = new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
        context.AddRange(
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "durability.eml",
                MediaType = "message/rfc822",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = $"durability:{Guid.NewGuid():N}",
                ReceivedAtUtc = occurredAtUtc,
                ProcessedAtUtc = occurredAtUtc,
                SourceReaderKey = "durability-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "Durability test fixture.",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId,
                PrincipalId = seeded.Id,
                SequenceLineageId = seeded.SequenceLineageId,
                Year = 2031,
                Sequence = sequence,
                Reference = (caseType == "audit" ? "a." : string.Empty) + $"QDOS{sequence:000}",
                Type = caseType,
                InitialState = "NotReady",
                // Lowercase, as ToCode writes it in production. The seed said
                // "Confirmed" and nothing noticed, because no test in this file
                // had ever read the case back through the Case query store.
                CustodyState = "confirmed",
                CustodyRootRemoteId = "case-root-id",
                OriginIntakeReceiptId = receiptId,
                CreatedAtUtc = occurredAtUtc,
                Version = 3,
                ConcurrencyToken = Guid.NewGuid()
            },
            new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = "NotReady",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return caseId;
    }

    private static async Task<Guid> SeedCurrentDocumentAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        int ordinal,
        string fileName,
        string? operationKey = null,
        DocumentSemanticRole role = DocumentSemanticRole.Instruction,
        string? sha256 = null,
        DocumentSource source = DocumentSource.StaffUpload)
    {
        await using var context = await database.CreateContextAsync();
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        context.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = ordinal,
                SourceOccurrenceIdentity = $"test-document:{occurrenceId:N}"
            },
            new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = fileName,
                MediaType = "application/pdf",
                ContentLength = 1,
                Sha256 = sha256 ?? new string('a', 64),
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "Staff:test",
                IsCurrent = true
            },
            new DocumentOccurrenceEntity
            {
                Id = occurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                Ordinal = ordinal,
                SemanticRole = role,
                Source = source,
                SourceOccurrenceIdentity = $"test-document:{occurrenceId:N}",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = operationKey ?? $"seed-document:{occurrenceId:N}"
            });
        await context.SaveChangesAsync();
        return occurrenceId;
    }

    private static async Task<Guid> VersionIdAsync(LocalDbTestDatabase database, Guid occurrenceId)
    {
        await using var context = await database.CreateContextAsync();
        return await context.Set<DocumentOccurrenceEntity>()
            .Where(item => item.Id == occurrenceId)
            .Select(item => item.VersionId)
            .SingleAsync();
    }

    private static async Task<Guid> SeedCurrentImageAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await StageImageAsync(context, caseId, documentId, versionId, occurrenceId);
        await context.SaveChangesAsync();
        return occurrenceId;
    }

    private static async Task StageImageAsync(PegasusDbContext context, Guid caseId,
        Guid documentId, Guid versionId, Guid occurrenceId)
    {
        // Each seeded image is the Case's next document.
        var ordinal = await context.Set<CaseDocumentEntity>().CountAsync(document => document.CaseId == caseId);
        context.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = ordinal,
                SourceOccurrenceIdentity = $"test-image:{occurrenceId:N}"
            },
            new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "third-party.jpg",
                MediaType = "image/jpeg",
                ContentLength = 1,
                Sha256 = new string('a', 64),
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = "Staff:test",
                IsCurrent = true
            },
            new DocumentOccurrenceEntity
            {
                Id = occurrenceId,
                CaseId = caseId,
                DocumentId = documentId,
                VersionId = versionId,
                SemanticRole = DocumentSemanticRole.Image,
                Source = DocumentSource.StaffUpload,
                SourceOccurrenceIdentity = $"test-image:{occurrenceId:N}",
                RecordedAtUtc = DateTimeOffset.UtcNow,
                OperationKey = $"seed-image:{occurrenceId:N}"
            });
    }

    private sealed class FailNextDocumentSaveInterceptor : SaveChangesInterceptor
    {
        private int failNextDocumentSave;

        public void FailNextDocumentSave() =>
            Interlocked.Exchange(ref failNextDocumentSave, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref failNextDocumentSave) == 1
                && eventData.Context is not null
                && eventData.Context.ChangeTracker.Entries<DocumentVersionEntity>()
                    .Any(entry => entry.State == EntityState.Added)
                && Interlocked.Exchange(ref failNextDocumentSave, 0) == 1)
            {
                throw new DbUpdateException("Injected document database failure.");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ManagedOnlyDocumentContentStore(IDocumentContentStore inner)
        : IDocumentContentStore
    {
        public bool RequiresCaseRootFolder { get; init; }

        public List<ManagedDocumentContentAddress> Addresses { get; } = [];

        public List<ManagedDocumentContentAddress> ReadAddresses { get; } = [];

        public Task StoreAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Managed custody addressing is required.");

        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            // A submission writes several files at the same time.
            lock (Addresses)
            {
                Addresses.Add(address);
            }
            return await inner.StoreVersionAsync(
                address,
                content,
                expectedSha256,
                cancellationToken);
        }

        public async Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            Addresses.Add(address);
            return await inner.StoreVersionAsync(
                address,
                content,
                contentLength,
                expectedSha256,
                cancellationToken);
        }

        public Task<Stream> OpenReadAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken) =>
            inner.OpenReadAsync(
                caseId,
                caseReference,
                versionId,
                expectedSha256,
                expectedLength,
                cancellationToken);

        public Task<Stream> OpenReadVersionAsync(
            ManagedDocumentContentAddress address,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken)
        {
            ReadAddresses.Add(address);
            return inner.OpenReadVersionAsync(address, expectedSha256, expectedLength, cancellationToken);
        }

        public Task DeleteAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            CancellationToken cancellationToken) =>
            inner.DeleteAsync(caseId, caseReference, versionId, cancellationToken);
    }
}
