using MotMileageEstimate = CollisionEngineers.MotMileage.MotMileageEstimate;
using MotMileageEstimateKind = CollisionEngineers.MotMileage.MotMileageEstimateKind;
using MotMileageEstimationPolicy = CollisionEngineers.MotMileage.MotMileageEstimationPolicy;
using MotMileageNoFillReason = CollisionEngineers.MotMileage.MotMileageNoFillReason;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The DVLA and DVSA lookup is enrichment. What it learns fills the
/// case's own empty vehicle fields as working values, and never displaces what
/// the documents already said — which is what stops one case showing two
/// rival mileages.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class VehicleLookupGapFillTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PhotoLinkSurvivesRegistrationCorrectionAndIsCheckedForTheNewCar(bool sent, bool fails)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var scope = database.CreateAsyncScope())
        {
            var writer = new EfPhotoCaptureCaseWriter(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), new PhotoTestClock());
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [CaseDataFieldNames.VehicleMileage] = "50000"
            };
            var filled = await writer.FillEmptyFieldsAsync(caseId, values, Guid.NewGuid(), "photo link", default);
            Assert.Contains(CaseDataFieldNames.VehicleMileage, filled);
        }
        await using (var context = await database.CreateContextAsync())
        {
            var photo = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceKind == "PhotoLink");
            Assert.Null(photo.Registration);
            if (sent)
            {
                var evidence = new CaseReportSentEvidenceEntity
                {
                    Id = Guid.NewGuid(), MailboxIdentity = "fixture", SentFolderIdentity = "sent",
                    ImmutableItemIdentity = "photo-sent", InternetMessageIdentity = "photo-sent@test.invalid",
                    ConversationIdentity = "conversation", ReplyChainIdentity = "reply-chain", SourceOccurrenceIdentity = "photo-sent",
                    SourceSha256 = new string('A', 64), MimeSha256 = new string('B', 64), SentAtUtc = FixedUtcNow,
                    DiscoveredAtUtc = FixedUtcNow, DiscoveredByKind = nameof(ActorKind.SystemWorker), DiscoveredBySubjectId = "test",
                    RetentionOperationKey = "photo-sent", RetentionRequestHash = new string('C', 64)
                };
                context.Add(evidence);
                (await context.CaseWorks.SingleAsync(item => item.Id == caseId)).ReportSentEvidenceId = evidence.Id;
                await context.SaveChangesAsync();
            }
        }
        var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "photo-correction-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "photo-correction", null, lease.Token)
                {
                    MileageUnchangedSinceOpen = true,
                    ClearVehicleData = true,
                    Vehicle = new(CorrectedRegistration, null, null, new(50000, CaseOdometerUnit.Miles, null), null)
                }, default);
        }
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            var photo = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceKind == "PhotoLink");
            var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == photo.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Standing", latest.Decision);
            Assert.Equal("NotCheckedYet", latest.CheckOutcome);
        }
        MotTestObservation[] history =
            [new(new DateOnly(2026, 8, 1), "PASSED", null, fails ? 100000 : 50000, VehicleMileageUnit.Miles)];
        if (sent)
        {
            var (generationId, _) = await SeedGenerationsAsync(database, caseId);
            await using (var context = await database.CreateContextAsync())
            {
                var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
                var lookup = new VehicleLookupResult(CorrectedRegistration, VehicleLookupOutcome.Current, "fixture", "1", "answer",
                    FixedUtcNow, FixedUtcNow, FixedUtcNow, null, history, null);
                await WorkMileageRejudge.ApplyAsync(context, caseId, caseId, fields, lookup, null, FixedUtcNow, default);
                await context.SaveChangesAsync();
                Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            }
            Assert.Equal("Confirmed", await database.ScalarAsync<string>(
                $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
        }
        await RecordLookupAsync(database, caseId, registration: CorrectedRegistration, motHistory: history,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));
        await using var after = await database.CreateContextAsync();
        var saved = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(fails && !sent ? null : "50000", CaseDataFieldValues.Accepted(saved, CaseDataFieldNames.VehicleMileage));
        var retained = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceKind == "PhotoLink");
        Assert.Null(retained.Registration);
        var result = await after.WorkMileageDecisions.Where(item => item.CandidateId == retained.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        var observation = await after.VehicleLookupObservations.SingleAsync(item => item.Registration == CorrectedRegistration);
        Assert.Equal(fails ? "Failed" : "Passed", result.CheckOutcome);
        Assert.Equal(fails && !sent ? "Held" : "Standing", result.Decision);
        Assert.Equal(observation.Id, result.ObservationId);
        Assert.NotNull(result.FloorMiles);
        Assert.NotNull(result.CeilingMiles);
        if (fails && !sent) Assert.Equal("ConflictingReadings", result.DecisionReason);
        if (sent) Assert.Equal("ReportSent", result.DecisionReason);
    }

    [Fact]
    public async Task ReaderVersionTwinDoesNotReapplyAnAlreadyStandingFigure()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var oldId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var currentId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var (name, type, value) in new[]
            {
                (CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, "50000"),
                (CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, "miles")
            })
            {
                context.CaseDataFields.Add(new CaseDataFieldEntity
                {
                    WorkId = caseId, FieldName = name, ValueKind = CaseDataCodes.Fact, ValueType = type,
                    Value = value, SourceKind = CaseDataCodes.IntakeEvidence, SourceIdentity = "same-report",
                    SourceLabel = "report", PolicyKey = "reader", PolicyVersion = 1
                });
            }
            foreach (var id in new[] { oldId, currentId })
            {
                context.WorkMileageCandidates.Add(new WorkMileageCandidateEntity
                {
                    Id = id, WorkId = caseId, SourceKind = "Document", Rank = 2,
                    SourceIdentity = "same-report", DataSourceKind = CaseDataCodes.IntakeEvidence,
                    DataSourceLabel = "report", Occurrence = id == oldId ? "reader:1" : "reader:2",
                    Value = 50000, Unit = "Miles", ObservedAtUtc = FixedUtcNow, Qualifier = "Reading",
                    PolicyKey = "reader", PolicyVersion = 1
                });
                context.WorkMileageDecisions.Add(new WorkMileageDecisionEntity
                {
                    Id = Guid.NewGuid(), CandidateId = id, Sequence = 1, CheckOutcome = "Passed",
                    Decision = id == oldId ? "Replaced" : "Standing",
                    DecisionReason = id == oldId ? "ReaderVersionChanged" : "Selected", DecidedAtUtc = FixedUtcNow
                });
            }
            await context.SaveChangesAsync();
        }
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        var historyCount = await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}'");
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            var changed = await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.MotEstimate, 50000, VehicleMileageUnit.Miles,
                    CaseDataCodes.VehicleLookup, "later-estimate", "lookup", "lookup", 1,
                    FixedUtcNow.AddDays(1), FixtureRegistration, Check: MileageCheckOutcome.Passed), default);
            await context.SaveChangesAsync();
            Assert.False(changed);
            Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            Assert.Equal(2, await context.WorkMileageDecisions.CountAsync(item => item.CandidateId == oldId || item.CandidateId == currentId));
        }
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
        Assert.Equal(historyCount, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}'"));
    }

    [Theory]
    [InlineData("old-mot", true)]
    [InlineData("old-exact", true)]
    [InlineData("old-document", true)]
    [InlineData("new-document", false)]
    [InlineData("no-plate", false)]
    [InlineData("staff", false)]
    [InlineData("pre-ladder", false)]
    [InlineData("legacy-protected", false)]
    public async Task SentWorkCorrectionRemovesOnlyAnOldPlateFigure(string scenario, bool removed)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var candidateId = Guid.NewGuid();
        var identity = scenario == "old-exact" ? candidateId.ToString("D") : "reading";
        await using (var context = await database.CreateContextAsync())
        {
            var staff = scenario == "staff";
            var sourceKind = staff ? CaseDataCodes.StaffCorrection
                : scenario is "old-mot" or "old-exact" or "legacy-protected"
                    ? CaseDataCodes.VehicleLookup : CaseDataCodes.IntakeEvidence;
            foreach (var (name, type, value) in new[]
            {
                (CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, "50000"),
                (CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, "miles")
            })
            {
                context.CaseDataFields.Add(new CaseDataFieldEntity
                {
                    WorkId = caseId, FieldName = name, ValueKind = staff ? CaseDataCodes.Confirmed : CaseDataCodes.Fact,
                    ValueType = type, Value = value, SourceKind = sourceKind, SourceIdentity = identity,
                    SourceLabel = "fixture", PolicyKey = "reader", PolicyVersion = 1,
                    ConfirmedByActor = staff ? "staff" : null, ConfirmedAtUtc = staff ? FixedUtcNow : null
                });
            }
            if (scenario != "pre-ladder")
            {
                context.WorkMileageCandidates.Add(new WorkMileageCandidateEntity
                {
                    Id = candidateId, WorkId = caseId, SourceKind = staff ? "Staff" : scenario == "old-exact" ? "ExactMot"
                        : scenario is "old-mot" or "legacy-protected" ? "MotEstimate" : "Document",
                    Rank = staff ? 1 : scenario is "old-mot" or "legacy-protected" ? 5 : 2, SourceIdentity = identity,
                    DataSourceKind = sourceKind, DataSourceLabel = "fixture",
                    Occurrence = scenario == "legacy-protected" ? "legacy-protected:50000:Miles" : "reader", Value = 50000,
                    Unit = "Miles", ObservedAtUtc = FixedUtcNow, Qualifier = "Reading", PolicyKey = "reader", PolicyVersion = 1,
                    Registration = scenario is "old-mot" or "old-exact" or "old-document" or "legacy-protected" ? FixtureRegistration
                        : scenario == "new-document" ? CorrectedRegistration : null
                });
                context.WorkMileageDecisions.Add(new WorkMileageDecisionEntity
                {
                    Id = Guid.NewGuid(), CandidateId = candidateId, Sequence = 1, CheckOutcome = "Passed",
                    Decision = "Standing", DecidedAtUtc = FixedUtcNow
                });
            }
            var evidence = new CaseReportSentEvidenceEntity
            {
                Id = Guid.NewGuid(), MailboxIdentity = "fixture", SentFolderIdentity = "sent",
                ImmutableItemIdentity = "sent-correction", InternetMessageIdentity = "sent-correction@test.invalid",
                ConversationIdentity = "conversation", ReplyChainIdentity = "reply-chain", SourceOccurrenceIdentity = "sent-correction",
                SourceSha256 = new string('A', 64), MimeSha256 = new string('B', 64), SentAtUtc = FixedUtcNow,
                DiscoveredAtUtc = FixedUtcNow, DiscoveredByKind = nameof(ActorKind.SystemWorker), DiscoveredBySubjectId = "test",
                RetentionOperationKey = "sent-correction", RetentionRequestHash = new string('C', 64)
            };
            context.Add(evidence);
            var work = await context.CaseWorks.SingleAsync(item => item.Id == caseId);
            work.ReportSentEvidenceId = evidence.Id;
            await context.SaveChangesAsync();
        }
        var (generationId, _) = await SeedGenerationsAsync(database, caseId);
        await using (var context = await database.CreateContextAsync())
        {
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId);
            snapshot.Fields.Single(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                && item.ValueKind == CaseDataCodes.Fact).Value = CorrectedRegistration;
            await WorkMileageWriter.WithdrawOldRegistrationAsync(context, snapshot, FixtureRegistration, FixedUtcNow, default);
            await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, FixtureRegistration, FixedUtcNow, default);
            await context.SaveChangesAsync();
            Assert.Equal(removed ? null : "50000", CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage));
            Assert.Equal(removed ? null : "miles", CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileageUnit));
            if (scenario != "pre-ladder")
            {
                var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidateId)
                    .OrderByDescending(item => item.Sequence).FirstAsync();
                Assert.Equal(removed ? "Withdrawn" : "Standing", latest.Decision);
            }
            if (removed)
            {
                await WorkMileageWriter.OfferAsync(context, caseId, caseId, snapshot.Fields,
                    new WorkMileageOffer(MileageCandidateSource.Document, 60000, VehicleMileageUnit.Miles,
                        CaseDataCodes.IntakeEvidence, "new-car-document", "report", "reader-new", 1,
                        FixedUtcNow.AddMinutes(1), CorrectedRegistration, Check: MileageCheckOutcome.Passed), default);
                await context.SaveChangesAsync();
                Assert.Null(CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage));
                var later = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
                    && item.SourceIdentity == "new-car-document");
                var decision = await context.WorkMileageDecisions.SingleAsync(item => item.CandidateId == later.Id);
                Assert.Equal("RecordedAfterReportSent", decision.Decision);
            }
        }
        Assert.Equal(removed ? "Stale" : "Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{generationId:D}'"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncheckedArrivalAndReconsiderationUseTheLookupAgreementRate(bool differentPlate)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history =
        [
            new(new DateOnly(2024, 8, 1), "PASSED", null, 30000, VehicleMileageUnit.Miles),
            new(new DateOnly(2025, 8, 1), "PASSED", null, 39125, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, motHistory: history);
        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        var earlier = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 51300, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "rate-document-a", "instruction", "reader-a", 1,
                earlier, null), default);
        await context.SaveChangesAsync();
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 50000, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "rate-document-b", "report", "reader-b", 1,
                earlier.AddDays(4), null), default);
        await context.SaveChangesAsync();
        Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        var documentIds = await context.WorkMileageCandidates.Where(item => item.WorkId == caseId
            && (item.SourceIdentity == "rate-document-a" || item.SourceIdentity == "rate-document-b"))
            .Select(item => item.Id).ToArrayAsync();
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 52000, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "rate-unread", "not viewed", "reader-c", 1,
                earlier.AddDays(5), differentPlate ? "XX11XXX" : null,
                Qualifier: differentPlate ? MileageCandidateQualifier.Reading : MileageCandidateQualifier.NotReading), default);
        await context.SaveChangesAsync();
        Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        await WorkMileageWriter.ReconsiderAsync(context, caseId, caseId, fields, documentIds, FixedUtcNow, default);
        await context.SaveChangesAsync();
        Assert.Equal("50000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));

        if (!differentPlate)
        {
            var late = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
                && item.SourceIdentity == "rate-document-b");
            var last = await context.WorkMileageDecisions.Where(item => item.CandidateId == late.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            context.WorkMileageDecisions.Add(new WorkMileageDecisionEntity
            {
                Id = Guid.NewGuid(), CandidateId = late.Id, Sequence = last.Sequence + 1,
                CheckOutcome = last.CheckOutcome, Decision = "RecordedAfterReportSent", DecidedAtUtc = FixedUtcNow
            });
            var auditId = Guid.NewGuid();
            context.CaseWorks.Add(new CaseWorkEntity
            {
                Id = auditId, CaseId = caseId, Kind = CaseWorkKinds.Audit, CreatedAtUtc = FixedUtcNow
            });
            await context.SaveChangesAsync();
            var auditFields = fields.Select(item => new CaseDataFieldEntity
            {
                WorkId = auditId, FieldName = item.FieldName, ValueKind = item.ValueKind,
                ValueType = item.ValueType, Value = item.Value, SourceKind = item.SourceKind,
                SourceIdentity = item.SourceIdentity, SourceLabel = item.SourceLabel,
                PolicyKey = item.PolicyKey, PolicyVersion = item.PolicyVersion,
                ConfirmedByActor = item.ConfirmedByActor, ConfirmedAtUtc = item.ConfirmedAtUtc
            }).ToList();
            var auditMileage = CaseDataFieldValues.AcceptedField(auditFields, CaseDataFieldNames.VehicleMileage)!;
            auditMileage.Value = "51300";
            auditMileage.SourceIdentity = "rate-document-a";
            var copied = await WorkMileageCandidateCopier.CopyAsync(context, caseId, auditId, default);
            await WorkMileageWriter.ReconsiderAsync(context, caseId, auditId, auditFields, copied, FixedUtcNow, default);
            Assert.Equal("50000", CaseDataFieldValues.Accepted(auditFields, CaseDataFieldNames.VehicleMileage));
        }
    }

    private static readonly DateTimeOffset FixedUtcNow =
        new(2026, 8, 22, 18, 47, 0, TimeSpan.Zero);

    [Fact]
    public async Task DashboardWorkBusyDeferralReturnsAttemptAndFinalFailurePersistsReason()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var assetId = Guid.NewGuid();
        var workId = Guid.NewGuid();
        await using (var setup = await database.CreateContextAsync())
        {
            var receiptId = await setup.CaseDataSnapshots.Where(item => item.WorkId == caseId)
                .Select(item => item.OriginIntakeReceiptId!.Value).SingleAsync();
            setup.IntakeAssets.Add(new IntakeAssetEntity
            {
                Id = assetId, IntakeReceiptId = receiptId, SourceLabel = "photo.jpg", FileName = "photo.jpg",
                MediaType = "image/jpeg", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
                ContentHash = new string('A', 64), StorageKey = assetId.ToString("N")
            });
            setup.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = workId, CaseId = caseId, Kind = ExternalWorkKinds.DashboardPhoto,
                OperationKey = $"dashboard:{caseId:N}:{assetId:N}:0123456789abcdef",
                State = "pending", DueAtUtc = FixedUtcNow
            });
            await setup.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDashboardPhotoWorkStore>();
        var claim = Assert.IsType<DashboardPhotoClaim>(await store.ClaimAsync(workId, FixedUtcNow, TimeSpan.FromMinutes(2), default));
        Assert.Equal(1, claim.AttemptCount);
        await store.RetryAsync(claim, FixedUtcNow, true, default);
        await using (var deferred = await database.CreateContextAsync())
            Assert.Equal(0, (await deferred.ExternalWorkItems.SingleAsync(item => item.Id == workId)).AttemptCount);
        for (var attempt = 1; attempt < IntakeOcrPolicy.MaximumAttempts; attempt++)
        {
            claim = Assert.IsType<DashboardPhotoClaim>(await store.ClaimAsync(workId, FixedUtcNow, TimeSpan.FromMinutes(2), default));
            Assert.Equal(attempt, claim.AttemptCount);
            await store.RetryAsync(claim, FixedUtcNow, false, default);
        }
        var processor = new ProcessDashboardPhoto(new DashboardReaderGate(true), store, new UnavailablePhotoReceipt(), null!, new PhotoTestClock());
        await processor.ExecuteAsync(workId, default);
        await using var verify = await database.CreateContextAsync();
        var completed = await verify.ExternalWorkItems.SingleAsync(item => item.Id == workId);
        Assert.Equal("completed", completed.State);
        Assert.Equal(IntakeOcrPolicy.MaximumAttempts, completed.AttemptCount);
        Assert.Equal(nameof(IOException), completed.ExternalReceipt);
        Assert.Null(completed.LeaseToken);
        var reading = await verify.DashboardMileageReadings.SingleAsync(item => item.IntakeAssetId == assetId);
        Assert.Equal(nameof(DashboardDeclineReason.RecognitionFailure), reading.DeclineReason);
        Assert.False(reading.LabelledDashboard);
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(claim.ReceiptId, default));
        Assert.False(await scope.ServiceProvider.GetRequiredService<IDashboardPhotoLabelLookup>()
            .IsDashboardCaptureAsync(receipt, assetId, default));
        var operations = await scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>()
            .GetAsync(100, FixedUtcNow, default);
        Assert.DoesNotContain(operations.Items, item => item.Id == workId);
    }

    private sealed class UnavailablePhotoReceipt : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) => throw new IOException();
    }

    private sealed class PhotoTestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => FixedUtcNow;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PoisonedDashboardWorkRecordsADeclineAndDoesNotAppearInOperations(bool useMemberToken)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var assetId = Guid.NewGuid();
        var workId = Guid.NewGuid();
        var captureId = Guid.NewGuid();
        Guid receiptId;
        await using (var setup = await database.CreateContextAsync())
        {
            receiptId = await setup.CaseDataSnapshots.Where(item => item.WorkId == caseId)
                .Select(item => item.OriginIntakeReceiptId!.Value).SingleAsync();
            if (useMemberToken)
            {
                var source = await setup.IntakeReceipts.SingleAsync(item => item.Id == receiptId);
                source.SourceChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.PhotoCapture);
                source.ExternalReceiptToken = PhotoCaptureIntakeRules.MemberToken(captureId, 1, 1);
            }
            setup.IntakeAssets.Add(new IntakeAssetEntity
            {
                Id = assetId, IntakeReceiptId = receiptId, SourceLabel = "photo.jpg", FileName = "photo.jpg",
                MediaType = "image/jpeg", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
                ContentHash = new string('A', 64), StorageKey = assetId.ToString("N")
            });
            setup.PhotoCaptures.Add(new PhotoCaptureEntity
            {
                Id = captureId, Origin = PhotoCaptureCodes.ToCode(PhotoCaptureOrigin.CaseLink),
                Destination = PhotoCaptureCodes.ToCode(PhotoCaptureDestination.Case), CaseId = caseId,
                DetailsJson = "{}", Mode = PhotoCaptureCodes.ToCode(PhotoCaptureMode.Guided),
                CreatedAtUtc = FixedUtcNow.AddDays(-1), ExpiresAtUtc = FixedUtcNow.AddDays(1)
            });
            setup.PhotoCaptureItems.Add(new PhotoCaptureItemEntity
            {
                Id = Guid.NewGuid(), CaptureId = captureId, ClientItemId = Guid.NewGuid(), Kind = "dashboard",
                Batch = 1, Ordinal = 1,
                FileName = "photo.jpg", MediaType = "image/jpeg", ContentHash = new string('A', 64), ContentLength = 1,
                IntakeReceiptId = receiptId, IntakeAssetId = useMemberToken ? null : assetId, ReceivedAtUtc = FixedUtcNow
            });
            setup.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = workId, CaseId = caseId, Kind = ExternalWorkKinds.DashboardPhoto,
                OperationKey = $"dashboard:{caseId:N}:{assetId:N}:0123456789abcdef",
                State = "pending", DueAtUtc = FixedUtcNow
            });
            await setup.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IExternalWorkStore>();
        await store.MarkPoisonedAsync(workId, FixedUtcNow, default);
        await store.MarkPoisonedAsync(workId, FixedUtcNow, default);
        await using var verify = await database.CreateContextAsync();
        var work = await verify.ExternalWorkItems.SingleAsync(item => item.Id == workId);
        Assert.Equal("completed", work.State);
        Assert.Equal("queue_poisoned", work.ExternalReceipt);
        var reading = await verify.DashboardMileageReadings.SingleAsync(item => item.IntakeAssetId == assetId);
        Assert.Equal(nameof(DashboardDeclineReason.RecognitionFailure), reading.DeclineReason);
        Assert.True(reading.LabelledDashboard);
        var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
            .GetAsync(receiptId, default));
        Assert.True(await scope.ServiceProvider.GetRequiredService<IDashboardPhotoLabelLookup>()
            .IsDashboardCaptureAsync(receipt, assetId, default));
        var operations = await scope.ServiceProvider.GetRequiredService<IRequestOperationsProjectionStore>()
            .GetAsync(100, FixedUtcNow, default);
        Assert.DoesNotContain(operations.Items, item => item.Id == workId);
    }

    [Fact]
    public async Task RetainedPhotoIsOfferedWhenAssociatedAndReplayDoesNotDuplicateIt()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var (receipt, reading) = await SeedDashboardReadingAsync(database, caseId, 125_000, false);
        await using var scope = database.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IDashboardMileageCandidateSink>();
        await sink.OfferAsync(receipt, reading, CancellationToken.None);
        await using (var before = await database.CreateContextAsync())
            Assert.False(await before.WorkMileageCandidates.AnyAsync(item => item.SourceIdentity == reading.IntakeAssetId.ToString("D")));
        var associated = receipt with { AcceptedCaseId = caseId };
        await sink.OfferAsync(associated, reading, CancellationToken.None);
        await sink.OfferAsync(associated, reading, CancellationToken.None);
        await using var after = await database.CreateContextAsync();
        var candidate = await after.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == reading.IntakeAssetId.ToString("D"));
        var decision = await after.WorkMileageDecisions.SingleAsync(item => item.CandidateId == candidate.Id);
        Assert.Equal(nameof(MileageCandidateSource.UnlabelledPhoto), candidate.SourceKind);
        Assert.Equal(nameof(MileageCheckOutcome.NotCheckedYet), decision.CheckOutcome);
        Assert.Null(CaseDataFieldValues.Accepted(
            await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync(), CaseDataFieldNames.VehicleMileage));
    }

    [Fact]
    public async Task PhotoCheckUsesReceiptTimeEvenWhenCaptureItemHasOldFileTimestamp()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var (receipt, reading) = await SeedDashboardReadingAsync(database, caseId, 125_000, true);
        var captureId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.PhotoCaptures.Add(new PhotoCaptureEntity
            {
                Id = captureId, Origin = PhotoCaptureCodes.ToCode(PhotoCaptureOrigin.CaseLink),
                Destination = PhotoCaptureCodes.ToCode(PhotoCaptureDestination.Case), CaseId = caseId,
                DetailsJson = "{}", Mode = PhotoCaptureCodes.ToCode(PhotoCaptureMode.Guided),
                CreatedAtUtc = FixedUtcNow.AddDays(-1), ExpiresAtUtc = FixedUtcNow.AddDays(1)
            });
            context.PhotoCaptureItems.Add(new PhotoCaptureItemEntity
            {
                Id = Guid.NewGuid(), CaptureId = captureId, ClientItemId = Guid.NewGuid(), Kind = "dashboard",
                FileName = "photo.jpg", MediaType = "image/jpeg", ContentHash = reading.ContentHash, ContentLength = 1,
                IntakeReceiptId = receipt.Id, IntakeAssetId = reading.IntakeAssetId,
                TakenAtUtc = FixedUtcNow.AddMonths(-14), ReceivedAtUtc = FixedUtcNow
            });
            await context.SaveChangesAsync();
        }
        await using var scope = database.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IDashboardMileageCandidateSink>()
            .OfferAsync(receipt with { AcceptedCaseId = caseId }, reading, CancellationToken.None);
        await using var verify = await database.CreateContextAsync();
        var candidate = await verify.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == reading.IntakeAssetId.ToString("D"));
        Assert.Equal(FixedUtcNow, candidate.ObservedAtUtc);
        Assert.Equal("ReceiptReceived", candidate.ReadingDateSource);
    }

    [Fact]
    public async Task CheckedPhotoFillRecordsWorkflowHistoryAndPreservesTheFillForAnOpenEdit()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (receipt, reading) = await SeedDashboardReadingAsync(database, caseId, 125_000, false);
        long beforeVersion;
        await using (var context = await database.CreateContextAsync())
            beforeVersion = await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
        await using var scope = database.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IDashboardMileageCandidateSink>();
        await sink.OfferAsync(receipt with { AcceptedCaseId = caseId }, reading, CancellationToken.None);
        await sink.OfferAsync(receipt with { AcceptedCaseId = caseId }, reading, CancellationToken.None);
        await using var verify = await database.CreateContextAsync();
        var events = await verify.CaseWorkflowEvents.Where(item => item.CaseId == caseId && item.AfterVersion > beforeVersion).ToListAsync();
        var entry = Assert.Single(events);
        Assert.Equal(EfVehicleCaptureFill.EventType, entry.EventType);
        Assert.Equal("photo.jpg", entry.Reason);
        Assert.Equal(beforeVersion, entry.BeforeVersion);
        Assert.Equal(beforeVersion + 1, entry.AfterVersion);
        Assert.NotNull(await verify.ActionHistory.SingleOrDefaultAsync(item => item.CorrelationId == entry.OperationKey));
        Assert.NotNull(await verify.CaseHistory.SingleOrDefaultAsync(item => item.OperationKey == entry.OperationKey));
        var fields = await verify.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        var (protectedFields, _, _) = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(verify, caseId, beforeVersion, fields, CancellationToken.None);
        Assert.Contains(CaseDataFieldNames.VehicleMileage, protectedFields);
        Assert.Contains(CaseDataFieldNames.VehicleMileageUnit, protectedFields);
        Assert.Equal("125000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
    }

    [Fact]
    public async Task ConflictingPhotosAreBothRetainedWithConflictHistory()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (receipt, first) = await SeedDashboardReadingAsync(database, caseId, 125_000, false);
        var (_, second) = await SeedDashboardReadingAsync(database, caseId, 140_000, false);
        await using var scope = database.CreateAsyncScope();
        var sink = scope.ServiceProvider.GetRequiredService<IDashboardMileageCandidateSink>();
        await sink.OfferAsync(receipt with { AcceptedCaseId = caseId }, first, CancellationToken.None);
        await sink.OfferAsync(receipt with { AcceptedCaseId = caseId }, second, CancellationToken.None);
        await using var verify = await database.CreateContextAsync();
        var candidates = await verify.WorkMileageCandidates.Where(item => item.WorkId == caseId
            && item.SourceKind == nameof(MileageCandidateSource.UnlabelledPhoto)).ToListAsync();
        Assert.Equal(2, candidates.Count);
        foreach (var candidate in candidates)
        {
            var latest = await verify.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Held", latest.Decision);
            Assert.Equal(nameof(MileageDecisionReason.ConflictingReadings), latest.DecisionReason);
            Assert.Equal(nameof(MileageCheckOutcome.Passed), latest.CheckOutcome);
            Assert.NotNull(latest.FloorMiles);
            Assert.NotNull(latest.CeilingMiles);
        }
        var accepted = CaseDataFieldValues.Accepted(
            await verify.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync(), CaseDataFieldNames.VehicleMileage);
        Assert.NotEqual("125000", accepted);
        Assert.NotEqual("140000", accepted);
    }

    private static async Task<(IntakeReceipt Receipt, DashboardMileageReading Reading)> SeedDashboardReadingAsync(
        LocalDbTestDatabase database, Guid caseId, int figure, bool labelled)
    {
        await using var context = await database.CreateContextAsync();
        var receiptId = await context.CaseDataSnapshots.Where(item => item.WorkId == caseId)
            .Select(item => item.OriginIntakeReceiptId!.Value).SingleAsync();
        var assetId = Guid.NewGuid();
        var hash = new string('A', 64);
        context.IntakeAssets.Add(new IntakeAssetEntity
        {
            Id = assetId, IntakeReceiptId = receiptId, SourceLabel = "photo.jpg", FileName = "photo.jpg",
            MediaType = "image/jpeg", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
            ContentHash = hash, StorageKey = assetId.ToString("N")
        });
        var key = $"dashboard:{receiptId:N}:{assetId:N}";
        context.DashboardMileageReadings.Add(new DashboardMileageReadingEntity
        {
            Id = Guid.NewGuid(), IntakeReceiptId = receiptId, IntakeAssetId = assetId, ContentHash = hash,
            LabelledDashboard = labelled, Figure = figure, Unit = nameof(DashboardMileageUnit.Miles), Confidence = 0.99,
            EngineVersion = "1", OperationKey = key
        });
        await context.SaveChangesAsync();
        var receipt = new IntakeReceipt(receiptId, "photo.jpg", "image/jpeg", 1, hash,
            new(IntakeSourceChannel.ManualUpload, "fixture"), FixedUtcNow, FixedUtcNow,
            IntakeDecision.NeedsSorting, "fixture", [], [], null, [], null, null, false, "fixture", "1", null, null);
        return (receipt, new DashboardMileageReading(receiptId, assetId, hash, labelled, figure,
            DashboardMileageUnit.Miles, 0.99, null, "1", key));
    }

    [Theory]
    [InlineData(false, 125000L, MileageCheckOutcome.NotCheckedYet)]
    [InlineData(true, 125000L, MileageCheckOutcome.Passed)]
    [InlineData(true, 5000L, MileageCheckOutcome.Failed)]
    public async Task UnlabelledPhotoIsRetainedAndOnlyFillsAfterItsMotCheck(
        bool hasHistory, long figure, MileageCheckOutcome expectedCheck)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        if (hasHistory) await RecordLookupAsync(database, caseId);
        var assetId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.UnlabelledPhoto, figure, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, assetId.ToString("D"), "photo.jpg", "dashboard-mileage", 1,
                    FixedUtcNow, null, RecordedAtUtc: FixedUtcNow, ReaderVersion: "1",
                    ReadingDateSource: "ReceiptReceived"), CancellationToken.None);
            await context.SaveChangesAsync();
        }
        await using var verify = await database.CreateContextAsync();
        var candidate = await verify.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == assetId.ToString("D"));
        var decision = await verify.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal(MileageCandidateSource.UnlabelledPhoto.ToString(), candidate.SourceKind);
        Assert.Equal(figure, candidate.Value);
        Assert.Equal("Miles", candidate.Unit);
        Assert.Equal("ReceiptReceived", candidate.ReadingDateSource);
        Assert.Equal(expectedCheck.ToString(), decision.CheckOutcome);
        if (hasHistory)
        {
            Assert.NotNull(decision.CheckVerdict);
            Assert.NotNull(decision.FloorMiles);
            Assert.NotNull(decision.CeilingMiles);
        }
        var fieldsAfter = await verify.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        var accepted = CaseDataFieldValues.Accepted(fieldsAfter, CaseDataFieldNames.VehicleMileage);
        if (expectedCheck == MileageCheckOutcome.Passed) Assert.Equal(figure.ToString(CultureInfo.InvariantCulture), accepted);
        else if (!hasHistory) Assert.Null(accepted);
        else Assert.NotEqual(figure.ToString(CultureInfo.InvariantCulture), accepted);
    }

    [Fact]
    public async Task LaterMotHistoryChecksAndCanResolveAnUnlabelledPhotoWithNoPrintedUnit()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var assetId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var receiptId = await context.CaseDataSnapshots.Where(item => item.WorkId == caseId)
                .Select(item => item.OriginIntakeReceiptId!.Value).SingleAsync();
            context.IntakeAssets.Add(new IntakeAssetEntity
            {
                Id = assetId, IntakeReceiptId = receiptId, SourceLabel = "photo.jpg", FileName = "photo.jpg",
                MediaType = "image/jpeg", Kind = "attachment", Disposition = "attachment", ContentLength = 1,
                ContentHash = new string('A', 64), StorageKey = "photo"
            });
            context.DashboardMileageReadings.Add(new DashboardMileageReadingEntity
            {
                Id = Guid.NewGuid(), IntakeReceiptId = receiptId, IntakeAssetId = assetId,
                ContentHash = new string('A', 64), LabelledDashboard = false, Figure = 125_000,
                Unit = "Unknown", Confidence = 0.99, EngineVersion = "1", OperationKey = $"dashboard:{receiptId:N}:{assetId:N}"
            });
            await context.SaveChangesAsync();
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.UnlabelledPhoto, 125_000, null,
                    CaseDataCodes.IntakeEvidence, assetId.ToString("D"), "photo.jpg", "dashboard-mileage", 1,
                    FixedUtcNow, null, RecordedAtUtc: FixedUtcNow, ReaderVersion: "1",
                    ReadingDateSource: "ReceiptReceived"), CancellationToken.None);
            await context.SaveChangesAsync();
        }
        await RecordLookupAsync(database, caseId);
        await using (var verify = await database.CreateContextAsync())
        {
            var candidate = await verify.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == assetId.ToString("D"));
            var decision = await verify.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Miles", candidate.Unit);
            Assert.Equal(MileageCheckOutcome.Passed.ToString(), decision.CheckOutcome);
            Assert.Equal("125000", CaseDataFieldValues.Accepted(
                await verify.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync(), CaseDataFieldNames.VehicleMileage));
        }
        await using (var context = await database.CreateContextAsync())
        {
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId);
            snapshot.Fields.Single(item => item.FieldName == CaseDataFieldNames.VehicleRegistration).Value = CorrectedRegistration;
            await WorkMileageWriter.WithdrawOldRegistrationAsync(context, snapshot, FixtureRegistration, FixedUtcNow, CancellationToken.None);
            await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, FixtureRegistration, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        MotTestObservation[] correctedHistory =
        [
            new(new(2022, 9, 25), "PASSED", null, 40_000, VehicleMileageUnit.Miles),
            new(new(2023, 9, 25), "PASSED", null, 52_000, VehicleMileageUnit.Miles),
            new(new(2024, 9, 25), "PASSED", null, 64_000, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 75_000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, registration: CorrectedRegistration, motHistory: correctedHistory);
        await using var rechecked = await database.CreateContextAsync();
        var corrected = await rechecked.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == assetId.ToString("D"));
        var correctedDecision = await rechecked.WorkMileageDecisions.Where(item => item.CandidateId == corrected.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("Kilometres", corrected.Unit);
        Assert.Equal(MileageCheckOutcome.Passed.ToString(), correctedDecision.CheckOutcome);
        Assert.Equal("Unknown", (await rechecked.DashboardMileageReadings.SingleAsync(item => item.IntakeAssetId == assetId)).Unit);
    }

    [Fact]
    public async Task PhotoWithoutRegistrationIsRecheckedForTheFirstPlateAndThenTheCorrectedPlate()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var assetId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId);
            var registration = snapshot.Fields.Single(item => item.FieldName == CaseDataFieldNames.VehicleRegistration);
            registration.Value = string.Empty;
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, snapshot.Fields,
                new WorkMileageOffer(MileageCandidateSource.UnlabelledPhoto, 125_000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, assetId.ToString("D"), "photo.jpg", "dashboard-mileage", 1,
                    FixedUtcNow, null, RecordedAtUtc: FixedUtcNow, ReaderVersion: "1", ReadingDateSource: "ReceiptReceived"),
                CancellationToken.None);
            Assert.Null(CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage));
            registration.Value = FixtureRegistration;
            await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, null, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        await RecordLookupAsync(database, caseId);
        await using (var context = await database.CreateContextAsync())
        {
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == caseId);
            Assert.Equal("125000", CaseDataFieldValues.Accepted(snapshot.Fields, CaseDataFieldNames.VehicleMileage));
            snapshot.Fields.Single(item => item.FieldName == CaseDataFieldNames.VehicleRegistration).Value = CorrectedRegistration;
            await WorkMileageWriter.WithdrawOldRegistrationAsync(context, snapshot, FixtureRegistration, FixedUtcNow, CancellationToken.None);
            await WorkMileageRejudge.AfterRegistrationCorrectionAsync(context, snapshot, FixtureRegistration, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        MotTestObservation[] history =
        [
            new(new(2022, 9, 25), "PASSED", null, 150_000, VehicleMileageUnit.Miles),
            new(new(2023, 9, 25), "PASSED", null, 165_000, VehicleMileageUnit.Miles),
            new(new(2024, 9, 25), "PASSED", null, 180_000, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 195_000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, registration: CorrectedRegistration, motHistory: history);
        await using var verify = await database.CreateContextAsync();
        var candidate = await verify.WorkMileageCandidates.SingleAsync(item => item.SourceIdentity == assetId.ToString("D"));
        var decision = await verify.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Null(candidate.Registration);
        Assert.Equal(MileageCheckOutcome.Failed.ToString(), decision.CheckOutcome);
        Assert.NotEqual("125000", CaseDataFieldValues.Accepted(
            await verify.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync(), CaseDataFieldNames.VehicleMileage));
    }

    /// <summary>The day every fixture answer is retrieved, which its MOT mileage estimate stands for.</summary>
    private static readonly DateOnly FixtureRetrievedOn = DateOnly.FromDateTime(FixedUtcNow.UtcDateTime);

    private static readonly ActionActor Staff =
        ActionActor.Staff(Guid.Parse("33333333-3333-3333-3333-333333333333"), [StaffRole.User]);

    /// <summary>The registration the seeded Case was instructed with.</summary>
    private const string FixtureRegistration = "ST66BCE";

    /// <summary>The registration staff correct the Case to.</summary>
    private const string CorrectedRegistration = "AB12CDE";

    private static readonly DateOnly FixtureTaxDueDate = new(2027, 3, 1);

    /// <summary>A synthetic VIN Glass's names for the vehicle, never a captured one.</summary>
    private const string GlassVin = "TESTVEH0A1B2C3D45";

    private static readonly DateOnly FixtureMotExpiry = new(2026, 9, 24);

    /// <summary>
    /// The facts only the lookup records, in the vocabulary's canonical form,
    /// as the fixture's answer carries them.
    /// </summary>
    private static readonly (string Path, string Value)[] FixtureDerivedFacts =
    [
        (AssessmentVocabulary.VehicleEngineCc, "1461"),
        (AssessmentVocabulary.VehicleFuel, "DIESEL"),
        (AssessmentVocabulary.VehicleColour, "BLUE"),
        (AssessmentVocabulary.VehicleTaxExpiry, "2027-03-01"),
        (AssessmentVocabulary.VehicleMotExpiry, "2026-09-24")
    ];

    /// <summary>
    /// An empty Case mileage takes the MOT mileage estimate for the day the
    /// answer was retrieved (operator, 16 October 2026), under the estimate's
    /// own key and version.
    /// </summary>
    [Fact]
    public async Task ALookupFillsAMileageTheDocumentsNeverCarried()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var estimate = MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn);
        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);

        await RecordLookupAsync(database, caseId);

        Assert.Equal(estimate.Miles?.ToString(CultureInfo.InvariantCulture), await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        Assert.Equal("miles", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage_unit' AND ValueKind = 'fact'"));
        // The working value carries Lookup provenance, which is what the
        // report's mileage-source sentence is derived from.
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        Assert.Equal(MotMileageEstimationPolicy.MethodKey, await database.ScalarAsync<string>(
            $"SELECT PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        Assert.Equal(MotMileageEstimationPolicy.MethodVersion, await database.ScalarAsync<int>(
            $"SELECT PolicyVersion FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        // Nothing is left at the suggestion tier for anyone to accept.
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND ValueKind = 'suggestion'"));
    }

    /// <summary>
    /// A single MOT reading still fills the Case mileage: there is always a
    /// figure when DVSA gives one (operator, 5 November 2026).
    /// </summary>
    [Fact]
    public async Task ASingleMotReadingFillsTheMileage()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history =
            [new(new(2025, 9, 25), "PASSED", FixtureMotExpiry, 121_823, VehicleMileageUnit.Miles)];

        await RecordLookupAsync(database, caseId, motHistory: history);

        Assert.Equal("121823", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        Assert.Equal(MotMileageEstimationPolicy.MethodKey, await database.ScalarAsync<string>(
            $"SELECT PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
    }

    /// <summary>
    /// Bounds and an abstention carry no figure, so the Case mileage stays
    /// empty; the observation still keeps the answer and the latest exact
    /// reading. An unconfirmed drop in the latest MOT is bounds (operator, 5
    /// November 2026).
    /// </summary>
    [Theory]
    [InlineData("range", MotMileageEstimateKind.QualifiedRange, MotMileageNoFillReason.UnconfirmedDrop)]
    [InlineData("no-mot-history", MotMileageEstimateKind.Abstention, MotMileageNoFillReason.NoMotHistory)]
    public async Task ARangeOrAnAbstentionFillsNoMileage(
        string row,
        MotMileageEstimateKind kind,
        MotMileageNoFillReason reason)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history = row == "range"
            ?
            [
                new(new(2024, 9, 25), "PASSED", null, 121_823, VehicleMileageUnit.Miles),
                new(new(2025, 9, 25), "PASSED", FixtureMotExpiry, 21_823, VehicleMileageUnit.Miles)
            ]
            : [];

        await RecordLookupAsync(database, caseId, motHistory: history);

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName IN ('vehicle_mileage', 'vehicle_mileage_unit')"));
        var observation = await LatestObservationAsync(database, caseId);
        Assert.Equal(kind, observation.Estimate?.Kind);
        Assert.Equal(reason, observation.EstimateNoFillReason);
        Assert.Equal(MotMileagePackage.Calculate(history), observation.Mileage);
        Assert.Equal(row == "range" ? "UnconfirmedDrop" : "NoMotHistory", await database.ScalarAsync<string>(
            $"SELECT Reason FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}'"));
    }

    /// <summary>
    /// A Case mileage staff already hold is never overwritten, and the
    /// observation still stores the estimate it would have been compared with.
    /// </summary>
    [Theory]
    [InlineData("failed")]
    [InlineData("wide")]
    [InlineData("lower")]
    [InlineData("range-failed")]
    public async Task APreLadderInstructionMileageSurvivesLookup(string scenario)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var original = scenario == "range-failed" ? "5000" : "68000";
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_mileage"}, {"fact"}, {"integer"}, {original}, {CaseDataCodes.IntakeEvidence}, {"instruction"}, {"instruction"}, {"instruction"}, {1})");
        }
        if (scenario == "range-failed")
        {
            var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
            await using var scope = database.CreateAsyncScope();
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "legacy-save-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "legacy-save", null, lease.Token)
                {
                    Vehicle = new(FixtureRegistration, null, null, new(5_000, CaseOdometerUnit.Miles, null), null)
                }, default);
            Assert.Equal(0, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM WorkMileageCandidates WHERE WorkId = '{caseId:D}'"));
        }
        var last = FixtureRetrievedOn.AddDays(-334);
        MotTestObservation[] wide = [new(last.AddDays(-365), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(last, "PASSED", null, 20_000, VehicleMileageUnit.Miles)];
        MotTestObservation[] lower = [new(FixtureRetrievedOn.AddDays(-10), "PASSED", null, 67_900, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId,
            outcome: scenario == "failed" ? VehicleLookupOutcome.Unavailable : VehicleLookupOutcome.Current,
            failure: scenario == "failed" ? new VehicleLookupFailure("dvsa_unavailable", true) : null,
            motHistory: scenario == "wide" ? wide : scenario == "range-failed"
                ? [new(FixtureRetrievedOn.AddDays(-10), "PASSED", null, 100_000, VehicleMileageUnit.Miles)] : lower);
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal(original, CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            if (scenario == "range-failed")
            {
                var legacy = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "instruction");
                var lastDecision = await context.WorkMileageDecisions.Where(item => item.CandidateId == legacy.Id)
                    .OrderByDescending(item => item.Sequence).FirstAsync();
                Assert.Equal("FailedLow", lastDecision.CheckVerdict);
                Assert.NotNull(lastDecision.ObservationId);
                Assert.NotNull(lastDecision.FloorMiles);
            }
        }
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}'"));
    }

    [Fact]
    public async Task AStaffMileageIsKeptAndTheEstimateIsStillStored()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {"vehicle_mileage"}, {"confirmed"}, {"integer"}, {"50000"}, {"staff_correction"}, {"staff"}, {"staff case-data correction"}, {"case-data-edit"}, {1}, {"staff"}, {FixedUtcNow})");
        }

        await RecordLookupAsync(database, caseId);

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage'"));
        Assert.Equal("50000", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'confirmed'"));
        var estimate = Assert.IsType<MotMileageEstimate>((await LatestObservationAsync(database, caseId)).Estimate);
        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);
        Assert.Equal(FixtureRetrievedOn, estimate.AsOf);
        Assert.Equal(MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles, estimate.Miles);
    }

    /// <summary>
    /// One MOT reading gives no rate of its own, so the lookup carries it
    /// forward at the vehicle's lifetime rate, but does not fill a Case.
    /// The observation keeps the estimate and its reason.
    /// </summary>
    [Fact]
    public async Task ASingleMotReadingAtTheLifetimeRateDoesNotFill()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        // Invented: 30,000 miles at a first test 1,000 days after first
        // registration, looked up 200 days later. 30 a day adds 6,000.
        var testedOn = FixtureRetrievedOn.AddDays(-200);
        MotTestObservation[] history = [new(testedOn, "PASSED", null, 30_000, VehicleMileageUnit.Miles)];

        await RecordLookupAsync(
            database,
            caseId,
            motHistory: history,
            firstRegisteredOn: testedOn.AddDays(-1_000));

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM VehicleLookupObservations WHERE JSON_VALUE(MileageEstimateJson, '$.noFillReason') = 'singleReadingLifetimeProjection'"));
        var observation = await LatestObservationAsync(database, caseId);
        Assert.Equal(CollisionEngineers.MotMileage.MotMileageNoFillReason.SingleReadingLifetimeProjection,
            observation.EstimateNoFillReason);
        var estimate = Assert.IsType<MotMileageEstimate>(observation.Estimate);
        Assert.Equal(36_000L, estimate.Miles);
        Assert.Equal(testedOn.AddDays(-1_000), estimate.Evidence.Lifetime?.StartedOn);
    }

    [Fact]
    public async Task ALookupDoesNotRetainItsTransientConflictWhenRejudgingFillsTheBox()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var early = FixedUtcNow.AddDays(-300);
        var later = FixedUtcNow.AddDays(-100);
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 40000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "early", "early", "reader", 1, early, FixtureRegistration), default);
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 80000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "later", "later", "reader", 1, later, FixtureRegistration), default);
            await context.SaveChangesAsync();
        }
        var before = await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}'");
        Assert.True(before > 0);
        MotTestObservation[] history =
        [
            new(DateOnly.FromDateTime(early.UtcDateTime), "PASSED", null, 40000, VehicleMileageUnit.Miles),
            new(DateOnly.FromDateTime(later.UtcDateTime), "PASSED", null, 80000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, motHistory: history);
        await using var after = await database.CreateContextAsync();
        var savedFields = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal("80000", CaseDataFieldValues.Accepted(savedFields, CaseDataFieldNames.VehicleMileage));
        Assert.Equal(before, await after.WorkMileageEmptyStates.CountAsync(item => item.WorkId == caseId));
    }

    [Fact]
    public async Task AFailedLookupDoesNotOverwriteAnExistingConflictReason()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {"vehicle_mileage"}, {"confirmed"}, {"integer"}, {""}, {"vehicle_lookup"}, {"lookup"}, {"lookup"}, {"mileage-check"}, {1}, {"system:mileage-ladder"}, {FixedUtcNow})");
            context.WorkMileageEmptyStates.Add(new() { Id = Guid.NewGuid(), WorkId = caseId,
                Reason = "ConflictingReadings", RecordedAtUtc = FixedUtcNow });
            await context.SaveChangesAsync();
        }
        await RecordLookupAsync(database, caseId, outcome: VehicleLookupOutcome.Unavailable,
            failure: new VehicleLookupFailure("dvsa_unavailable", true));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}' AND Reason = 'ConflictingReadings'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}'"));
    }

    [Fact]
    public async Task APartialDvsaFailureKeepsThePriorSuccessfulNoFillReason()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var last = FixtureRetrievedOn.AddDays(-334);
        MotTestObservation[] wide = [new(last.AddDays(-365), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(last, "PASSED", null, 20_000, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: wide);
        await RecordLookupAsync(database, caseId, outcome: VehicleLookupOutcome.Partial,
            failure: new VehicleLookupFailure("dvsa_unavailable", true), motHistory: [],
            recordedAtUtc: FixedUtcNow.AddMinutes(1));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}' AND Reason = 'RangeWiderThanLimit'"));
    }

    [Theory]
    [InlineData("dvla_unavailable", "NoMotHistory")]
    [InlineData("dvsa_unavailable", "LookupUnavailable")]
    public async Task EmptyPartialAnswersKeepWhichProviderFailed(string failureCode, string expectedReason)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId, outcome: VehicleLookupOutcome.Partial,
            failure: new VehicleLookupFailure(failureCode, Retryable: true), motHistory: []);
        Assert.Equal(expectedReason, await database.ScalarAsync<string>(
            $"SELECT TOP (1) Reason FROM WorkMileageEmptyStates WHERE WorkId = '{caseId:D}' ORDER BY RecordedAtUtc DESC"));
        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 50000, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "report", "report", "reader", 1, FixedUtcNow, FixtureRegistration), default);
        await context.SaveChangesAsync();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "report");
        var check = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("CannotCheck", check.CheckOutcome);
        Assert.Equal(expectedReason, check.CheckReason);
    }

    [Theory]
    [InlineData(CaseOdometerUnit.Miles, "miles", "Miles")]
    [InlineData(CaseOdometerUnit.Kilometres, "kilometres", "Kilometres")]
    public async Task StaffMileageIsCheckedAtSaveAndRecheckedWithoutBeingOverwritten(
        CaseOdometerUnit unit, string expectedCaseUnit, string expectedCandidateUnit)
    {
        var figure = unit == CaseOdometerUnit.Kilometres ? 159_000L : 1_000L;
        var figureText = figure.ToString(CultureInfo.InvariantCulture);
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history = [new(FixtureRetrievedOn, "PASSED", null, 100000, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: history);
        var firstObservation = (await LatestObservationAsync(database, caseId)).Id;
        var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "staff-check-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "staff-check", null, lease.Token)
                {
                    MileageTyped = true,
                    Vehicle = new(FixtureRegistration, "RENAULT", "CAPTUR",
                        new CaseWorkspaceOdometer(figure, unit, null), null, "2016")
                }, default);
        }
        async Task AssertStaffCheckAsync(Guid expectedObservation)
        {
            await using var context = await database.CreateContextAsync();
            var staff = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceKind == "Staff");
            var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == staff.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Standing", latest.Decision);
            Assert.Equal("FailedLow", latest.CheckVerdict);
            Assert.Equal(expectedObservation, latest.ObservationId);
            Assert.NotNull(latest.FloorMiles);
            Assert.NotNull(latest.CeilingMiles);
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal(figureText, CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            Assert.Equal(figure, staff.Value);
            Assert.Equal(expectedCaseUnit, CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileageUnit));
            Assert.Equal(expectedCandidateUnit, staff.Unit);
        }
        await AssertStaffCheckAsync(firstObservation);
        await RecordLookupAsync(database, caseId, motHistory: history, recordedAtUtc: FixedUtcNow.AddMinutes(1));
        var secondObservation = await database.ScalarAsync<Guid>(
            $"SELECT TOP (1) Id FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}') ORDER BY RecordedAtUtc DESC");
        await AssertStaffCheckAsync(secondObservation);

        version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "staff-correction-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "staff-plate-correction", null, lease.Token)
                {
                    ClearVehicleData = true,
                    Vehicle = new(CorrectedRegistration, "RENAULT", "CAPTUR",
                        new CaseWorkspaceOdometer(figure, unit, null), null, "2016")
                }, default);
        }
        await using (var context = await database.CreateContextAsync())
        {
            var staff = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceKind == "Staff");
            var pending = await context.WorkMileageDecisions.Where(item => item.CandidateId == staff.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("NotCheckedYet", pending.CheckOutcome);
            Assert.Null(pending.CheckVerdict);
            Assert.Null(pending.ObservationId);
            Assert.Null(pending.FloorMiles);
            Assert.Null(pending.CeilingMiles);
        }
        await RecordLookupAsync(database, caseId, registration: CorrectedRegistration,
            motHistory: history, recordedAtUtc: FixedUtcNow.AddMinutes(2));
        var correctedObservation = await database.ScalarAsync<Guid>(
            $"SELECT TOP (1) Id FROM VehicleLookupObservations WHERE Registration = '{CorrectedRegistration}' AND WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}') ORDER BY RecordedAtUtc DESC");
        await AssertStaffCheckAsync(correctedObservation);
    }

    [Fact]
    public async Task CorrectingRegistrationPreservesPreLadderMileageAndUnit()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_mileage"}, {"fact"}, {"integer"}, {"68000"}, {CaseDataCodes.IntakeEvidence}, {"instruction"}, {"instruction"}, {"reader"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_mileage_unit"}, {"fact"}, {"text"}, {"Miles"}, {CaseDataCodes.IntakeEvidence}, {"instruction"}, {"instruction"}, {"reader"}, {1})");
        }
        var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "legacy-correction-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "legacy-correction", null, lease.Token)
                {
                    ClearVehicleData = true,
                    Vehicle = new(CorrectedRegistration, null, null, new(68_000, CaseOdometerUnit.Miles, null), null)
                }, default);
        }
        await using var after = await database.CreateContextAsync();
        var fields = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal("68000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        Assert.Equal("Miles", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileageUnit));
        Assert.Empty(await after.WorkMileageCandidates.Where(item => item.WorkId == caseId).ToListAsync());
    }

    [Fact]
    public async Task EnteringTheFirstRegistrationLeavesTheDocumentNotCheckedYet()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM CaseDataFields WHERE WorkId = {caseId} AND FieldName = {"vehicle_registration"}");
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 52_000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "instruction-first-plate", "instruction", "reader", 1, FixedUtcNow, null), default);
            await context.SaveChangesAsync();
        }
        var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "first-plate-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "first-plate", null, lease.Token)
                {
                    Vehicle = new(FixtureRegistration, null, null, new(52_000, CaseOdometerUnit.Miles, null), null)
                }, default);
        }
        await using var after = await database.CreateContextAsync();
        var fieldsAfter = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal("52000", CaseDataFieldValues.Accepted(fieldsAfter, CaseDataFieldNames.VehicleMileage));
        var document = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "instruction-first-plate");
        var check = await after.WorkMileageDecisions.Where(item => item.CandidateId == document.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("NotCheckedYet", check.CheckOutcome);
        Assert.Null(check.CheckVerdict);
        Assert.Null(check.CheckReason);
        Assert.Null(check.ObservationId);
        Assert.Null(check.FloorMiles);
        Assert.Null(check.CeilingMiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingRegistrationResetsEverySurvivingCheck(bool staff)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history = [new(FixtureRetrievedOn, "PASSED", null, 80_000, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: history);
        if (staff)
        {
            var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
            await using var scope = database.CreateAsyncScope();
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "blank-plate-staff-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "blank-plate-staff", null, lease.Token)
                {
                    MileageTyped = true,
                    Vehicle = new(FixtureRegistration, "RENAULT", "CAPTUR", new(80_000, CaseOdometerUnit.Miles, null), null, "2016")
                }, default);
        }
        else
        {
            await using var context = await database.CreateContextAsync();
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 80_000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "plate-free-document", "instruction", "reader", 1, FixedUtcNow, null), default);
            await context.SaveChangesAsync();
        }
        var currentVersion = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, currentVersion, Staff, "blank-plate-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, currentVersion, Staff, "blank-plate", null, lease.Token)
                {
                    ClearVehicleData = true,
                    Vehicle = new(null, "RENAULT", "CAPTUR", new(80_000, CaseOdometerUnit.Miles, null), null, "2016")
                }, default);
        }
        await using var after = await database.CreateContextAsync();
        var candidate = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceKind == (staff ? "Staff" : "Document"));
        var check = await after.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("NotCheckedYet", check.CheckOutcome);
        Assert.Null(check.CheckVerdict);
        Assert.Null(check.CheckReason);
        Assert.Null(check.ObservationId);
        Assert.Null(check.FloorMiles);
        Assert.Null(check.CeilingMiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessiveCorrectionsKeepStaffClearedDocumentsSetAside(bool lookupBeforeSecondCorrection)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 80_000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "instruction-document", "instruction", "reader", 1, FixedUtcNow, null), default);
            await context.SaveChangesAsync();
        }
        async Task SaveAsync(string registration, CaseWorkspaceOdometer? mileage, string key)
        {
            var version = await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
            await using var scope = database.CreateAsyncScope();
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, $"{key}-lease"), default);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, key, null, lease.Token)
                {
                    ClearVehicleData = true,
                    Vehicle = new(registration, null, null, mileage, null)
                }, default);
        }
        await SaveAsync(FixtureRegistration, null, "clear-old-mileage");
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
                new WorkMileageOffer(MileageCandidateSource.Document, 81_000, VehicleMileageUnit.Miles,
                    CaseDataCodes.IntakeEvidence, "document-during-clear", "later document", "reader", 1,
                    FixedUtcNow.AddMinutes(1), null), default);
            await context.SaveChangesAsync();
        }
        await SaveAsync(CorrectedRegistration, null, "correct-after-clear");
        await using (var context = await database.CreateContextAsync())
        {
            var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            var document = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "instruction-document");
            var last = await context.WorkMileageDecisions.Where(item => item.CandidateId == document.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Replaced", last.Decision);
            Assert.Equal("StaffCleared", last.DecisionReason);
            var intervening = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "document-during-clear");
            var interveningLast = await context.WorkMileageDecisions.Where(item => item.CandidateId == intervening.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Replaced", interveningLast.Decision);
            Assert.Equal("StaffCleared", interveningLast.DecisionReason);
        }
        MotTestObservation[] newHistory = [new(FixtureRetrievedOn.AddDays(-10), "PASSED", null, 100_000, VehicleMileageUnit.Miles)];
        if (lookupBeforeSecondCorrection)
        {
            await RecordLookupAsync(database, caseId, registration: CorrectedRegistration, motHistory: newHistory);
            await using var beforeCorrection = await database.CreateContextAsync();
            var fields = await beforeCorrection.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Equal("100000", CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
        }
        const string thirdRegistration = "CC33CCC";
        await SaveAsync(thirdRegistration,
            lookupBeforeSecondCorrection ? new CaseWorkspaceOdometer(100_000, CaseOdometerUnit.Miles, null) : null,
            "second-correction-after-clear");
        await using (var afterCorrection = await database.CreateContextAsync())
        {
            var fields = await afterCorrection.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
            Assert.Null(CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));
            var document = await afterCorrection.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "instruction-document");
            var latest = await afterCorrection.WorkMileageDecisions.Where(item => item.CandidateId == document.Id)
                .OrderByDescending(item => item.Sequence).FirstAsync();
            Assert.Equal("Replaced", latest.Decision);
            Assert.Equal("StaffCleared", latest.DecisionReason);
        }
        await RecordLookupAsync(database, caseId, registration: thirdRegistration, motHistory: newHistory,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));
        await using var after = await database.CreateContextAsync();
        var current = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal("100000", CaseDataFieldValues.Accepted(current, CaseDataFieldNames.VehicleMileage));
        var heldDocument = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "instruction-document");
        var decision = await after.WorkMileageDecisions.Where(item => item.CandidateId == heldDocument.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal("Replaced", decision.Decision);
        Assert.Equal("StaffCleared", decision.DecisionReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedLookupUsesEarlierSuccessfulHistoryWhenAvailable(bool earlierSuccess)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        Guid? successfulId = null;
        if (earlierSuccess)
        {
            await RecordLookupAsync(database, caseId);
            successfulId = (await LatestObservationAsync(database, caseId)).Id;
        }
        await RecordLookupAsync(database, caseId, outcome: VehicleLookupOutcome.Unavailable,
            failure: new VehicleLookupFailure("provider_unavailable", Retryable: true));
        await using var context = await database.CreateContextAsync();
        var fields = await context.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        await WorkMileageWriter.OfferAsync(context, caseId, caseId, fields,
            new WorkMileageOffer(MileageCandidateSource.Document, 50000, VehicleMileageUnit.Miles,
                CaseDataCodes.IntakeEvidence, "report", "report", "reader", 1,
                FixedUtcNow, FixtureRegistration), default);
        await context.SaveChangesAsync();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId && item.SourceIdentity == "report");
        var last = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal(successfulId, last.ObservationId);
        Assert.Equal(earlierSuccess ? "Failed" : "CannotCheck", last.CheckOutcome);
        if (!earlierSuccess) Assert.Equal("LookupUnavailable", last.CheckReason);
    }

    /// <summary>
    /// An observation recorded before the lifetime interval existed holds an
    /// estimate without that member, and still reads.
    /// </summary>
    [Fact]
    public async Task AnEstimateStoredBeforeTheLifetimeIntervalStillReads()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);

        await database.ExecuteAsync(
            """UPDATE VehicleLookupObservations SET MileageEstimateJson = REPLACE(MileageEstimateJson, ',"lifetime":null', '')""");

        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM VehicleLookupObservations WHERE MileageEstimateJson LIKE '%lifetime%'"));
        var estimate = Assert.IsType<MotMileageEstimate>((await LatestObservationAsync(database, caseId)).Estimate);
        Assert.Null(estimate.Evidence.Lifetime);
        Assert.Equal(MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles, estimate.Miles);
    }

    /// <summary>
    /// The store derives the estimate again and refuses one that differs,
    /// recording nothing.
    /// </summary>
    [Fact]
    public async Task ASuppliedEstimateThatDiffersFromTheDerivedOneIsRefused()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await Assert.ThrowsAsync<InvalidDataException>(() => RecordLookupAsync(
            database,
            caseId,
            supplied: derived => derived with
            {
                Estimate = MotMileagePackage.Estimate(derived.Result.MotTests, FixtureRetrievedOn.AddDays(-1))
            }));

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage'"));
    }

    /// <summary>
    /// A staff save that replaces an estimated Case mileage records the
    /// disposition beside the observation, and one Case history event; the
    /// staff figure is the Case's. Over an exact MOT reading it records
    /// neither (operator, 16 October 2026).
    /// </summary>
    [Theory]
    [InlineData("estimate", true)]
    [InlineData("exact", false)]
    public async Task AStaffFigureOverAnEstimateRecordsItsDisposition(string row, bool disposes)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        // An MOT test on the day of the lookup is read exactly, not estimated.
        MotTestObservation[] history = disposes
            ? FixtureMotHistory()
            : [.. FixtureMotHistory(), new(FixtureRetrievedOn, "PASSED", null, 132_500, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: history);
        var filled = Assert.IsType<MotMileageEstimate>((await LatestObservationAsync(database, caseId)).Estimate);
        Assert.Equal(disposes ? MotMileageEstimateKind.Estimate : MotMileageEstimateKind.Exact, filled.Kind);
        if (!disposes)
        {
            Assert.Equal("Passed", await database.ScalarAsync<string>(
                $"SELECT TOP (1) d.CheckOutcome FROM WorkMileageDecisions d JOIN WorkMileageCandidates c ON c.Id = d.CandidateId WHERE c.WorkId = '{caseId:D}' AND c.SourceKind = 'ExactMot' ORDER BY d.Sequence DESC"));
        }
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, $"staff-mileage-lease-{row}"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, $"staff-mileage-{row}", null, lease.Token)
                {
                    // The looked-up year as the page shows it: an emptied box
                    // would record a clear.
                    Vehicle = new(
                        FixtureRegistration,
                        "RENAULT",
                        "CAPTUR",
                        new CaseWorkspaceOdometer(140_000, CaseOdometerUnit.Miles, null),
                        null,
                        "2016")
                },
                CancellationToken.None);
        }

        Assert.Equal("staff_correction", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'confirmed' AND Value = '140000'"));
        Assert.Equal(disposes ? 1 : 0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseHistory WHERE CaseId = '{caseId:D}' AND EventType = 'case_mileage_estimate_disposed'"));
        var disposition = (await LatestObservationAsync(database, caseId)).EstimateDisposition;
        if (disposes)
        {
            var recorded = Assert.IsType<MotMileageEstimateDisposition>(disposition);
            Assert.Equal(
                new MotMileageEstimateDisposition(
                    MotMileageEstimationPolicy.MethodKey,
                    MotMileageEstimationPolicy.MethodVersion,
                    FixtureRetrievedOn,
                    filled.Miles!.Value,
                    140_000,
                    ActorKind.Staff,
                    Staff.SubjectId,
                    recorded.DisposedAtUtc),
                recorded);
        }
        else
        {
            Assert.Null(disposition);
        }
    }

    [Fact]
    public async Task ALookupFillsTheManufactureYear()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await RecordLookupAsync(database, caseId);

        Assert.Equal("2016", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_year' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_year' AND ValueKind = 'fact'"));
    }

    /// <summary>
    /// Image intake links the new Case in the moment a lookup reads it. The
    /// lookup's event would take the version the link already took, the
    /// database refuses it, and the outcome is recorded on a second read
    /// instead of failing the invocation.
    /// </summary>
    [Fact]
    public async Task AnOutcomeRecordedWhileAnotherWriterAdvancesTheCaseIsRecordedOnTheNextVersion()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var racing = new AdvancingContextFactory(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>());

        await RecordLookupAsync(database, caseId, store: new EfVehicleLookupWorkStore(racing));

        Assert.Equal(1, racing.Advances);
        Assert.Equal(2L, await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = 'intake_case_auto_linked' AND AfterVersion = 1"));
        Assert.Equal(2L, await database.ScalarAsync<long>(
            $"SELECT AfterVersion FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType LIKE 'vehicle_lookup_%'"));
        Assert.Equal("completed", await database.ScalarAsync<string>(
            $"SELECT State FROM ExternalWorkItems WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// Advances the Case by one version, as another writer would, the first
    /// time a context is about to save a lookup's outcome event.
    /// </summary>
    private sealed class AdvancingContextFactory(IDbContextFactory<PegasusDbContext> inner)
        : IDbContextFactory<PegasusDbContext>
    {
        public int Advances { get; private set; }

        public PegasusDbContext CreateDbContext() => Watch(inner.CreateDbContext());

        public async Task<PegasusDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Watch(await inner.CreateDbContextAsync(cancellationToken));

        private PegasusDbContext Watch(PegasusDbContext context)
        {
            context.SavingChanges += (_, _) =>
            {
                var outcome = context.ChangeTracker.Entries<CaseWorkflowEventEntity>().FirstOrDefault(entry =>
                    entry.State == EntityState.Added
                    && entry.Entity.EventType.StartsWith("vehicle_lookup_", StringComparison.Ordinal));
                if (Advances == 0 && outcome is not null)
                {
                    Advances++;
                    AdvanceAsync(outcome.Entity.CaseId).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                }
            };
            return context;
        }

        private async Task AdvanceAsync(Guid caseId)
        {
            await using var other = await inner.CreateDbContextAsync();
            var workflow = await other.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            var before = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            other.CaseWorkflowEvents.Add(new()
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                Workflow = workflow,
                EventType = "intake_case_auto_linked",
                OperationKey = $"race-{Guid.NewGuid():N}",
                RequestHash = new string('0', 64),
                ActorKind = ActorKind.SystemWorker.ToString(),
                ActorSubjectId = "image-intake-automation",
                ActorRolesJson = "[]",
                OccurredAtUtc = FixedUtcNow,
                BeforeVersion = before,
                AfterVersion = workflow.Version,
            });
            await other.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task RecordOutcomeWritesTheDerivedVehicleTypeAsAutomation()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await RecordLookupAsync(database, caseId);

        Assert.Equal("car", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal(ActorKind.Automation.ToString(), await database.ScalarAsync<string>(
            $"SELECT RecordedByKind FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal("vehicle-lookup", await database.ScalarAsync<string>(
            $"SELECT RecordedBy FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}' AND RecordedByKind = 'Automation'"));
        Assert.Equal("M1", await database.ScalarAsync<string>(
            $"SELECT TypeApproval FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
        Assert.Equal("2 AXLE RIGID BODY", await database.ScalarAsync<string>(
            $"SELECT Wheelplan FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
        Assert.Equal(1_800, await database.ScalarAsync<int>(
            $"SELECT RevenueWeightKg FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
    }

    /// <summary>
    /// Engine capacity, fuel, colour, tax expiry and MOT expiry are the
    /// lookup's own facts: it records each with its own provenance, and the
    /// readiness rail names none of them.
    /// </summary>
    [Fact]
    public async Task RecordOutcomeWritesTheLookupsOwnFacts()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await RecordLookupAsync(database, caseId);

        var rows = await DerivedFactRowsAsync(database, caseId);
        Assert.Equal(FixtureDerivedFacts.Length, rows.Count);
        foreach (var (path, value) in FixtureDerivedFacts)
        {
            var row = Assert.Single(rows, item => item.FieldPath == path);
            Assert.Equal(value, row.Value);
            Assert.Equal(ActorKind.Automation.ToString(), row.RecordedByKind);
            Assert.Equal("vehicle-lookup", row.RecordedBy);
        }
        Assert.Equal("BLUE", await database.ScalarAsync<string>(
            $"SELECT Colour FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
        Assert.Equal("2027-03-01", await database.ScalarAsync<string>(
            $"SELECT CONVERT(char(10), TaxDueDate, 23) FROM VehicleLookupObservations WHERE WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));

        // The store only projects; the readiness rail is Core's to evaluate.
        await using var scope = database.CreateAsyncScope();
        var projection = Assert.IsType<CaseAssessmentProjection>(
            await scope.ServiceProvider.GetRequiredService<ICaseAssessmentStore>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluateReadiness(projection),
            item => item.Field is { } field && AssessmentVocabulary.LookupDerivedPaths.Contains(field));
    }

    [Fact]
    public async Task AnUnchangedDerivedFactIsNotRestampedAndDoesNotStale()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(database, caseId, recordedAtUtc: FixedUtcNow.AddMinutes(1));

        var rows = await DerivedFactRowsAsync(database, caseId);
        Assert.Equal(FixtureDerivedFacts.Length, rows.Count);
        Assert.All(rows, row => Assert.Equal(FixedUtcNow, row.RecordedAtUtc));
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
    }

    [Fact]
    public async Task AChangedDerivedFactReplacesTheEarlierAndStalesTheReport()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);
        var changedAtUtc = FixedUtcNow.AddMinutes(1);

        // The report prints the fuel beside the engine size.
        await RecordLookupAsync(database, caseId, fuel: "PETROL", recordedAtUtc: changedAtUtc);

        var fuel = Assert.Single(
            await DerivedFactRowsAsync(database, caseId),
            item => item.FieldPath == AssessmentVocabulary.VehicleFuel);
        Assert.Equal("PETROL", fuel.Value);
        Assert.Equal(changedAtUtc, fuel.RecordedAtUtc);
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
        Assert.Equal(
            CaseReportStaleReasons.AssessmentFactsChanged,
            await database.ScalarAsync<string>(
                $"SELECT Reason FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'case_report_generation_stale'"));
    }

    /// <summary>
    /// The colour is recorded on the Case and the report does not print it
    /// (operator, 27 September 2026), so a changed colour replaces the earlier
    /// one and leaves the report current.
    /// </summary>
    [Fact]
    public async Task AChangedDerivedFactTheReportDoesNotPrintLeavesTheReportCurrent()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);
        var changedAtUtc = FixedUtcNow.AddMinutes(1);

        await RecordLookupAsync(database, caseId, colour: "RED", recordedAtUtc: changedAtUtc);

        var colour = Assert.Single(
            await DerivedFactRowsAsync(database, caseId),
            item => item.FieldPath == AssessmentVocabulary.VehicleColour);
        Assert.Equal("RED", colour.Value);
        Assert.Equal(changedAtUtc, colour.RecordedAtUtc);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
    }

    /// <summary>
    /// A complete answer describes the vehicle as it now stands, so a fact it
    /// no longer carries is cleared rather than left behind from an earlier
    /// answer.
    /// </summary>
    [Fact]
    public async Task ACompleteAnswerClearsADerivedFactItNoLongerCarries()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(
            database,
            caseId,
            engineCapacityCc: null,
            clearMot: true,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        var paths = (await DerivedFactRowsAsync(database, caseId)).Select(item => item.FieldPath).ToArray();
        Assert.DoesNotContain(AssessmentVocabulary.VehicleEngineCc, paths);
        Assert.DoesNotContain(AssessmentVocabulary.VehicleMotExpiry, paths);
        Assert.Equal(3, paths.Length);
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
    }

    /// <summary>
    /// A partial answer is silent about what its failed provider would have
    /// said, and that silence never erases an earlier answer.
    /// </summary>
    [Fact]
    public async Task APartialAnswerLeavesWhatItDoesNotCarry()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);

        await RecordLookupAsync(
            database,
            caseId,
            engineCapacityCc: null,
            fuel: "Diesel",
            colour: null,
            clearTax: true,
            outcome: VehicleLookupOutcome.Partial,
            failure: new("dvla_unavailable", Retryable: true),
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        var rows = await DerivedFactRowsAsync(database, caseId);
        Assert.Equal("1461", Assert.Single(rows, item => item.FieldPath == AssessmentVocabulary.VehicleEngineCc).Value);
        Assert.Equal("BLUE", Assert.Single(rows, item => item.FieldPath == AssessmentVocabulary.VehicleColour).Value);
        Assert.Equal("2027-03-01", Assert.Single(rows, item => item.FieldPath == AssessmentVocabulary.VehicleTaxExpiry).Value);
        Assert.Equal("Diesel", Assert.Single(rows, item => item.FieldPath == AssessmentVocabulary.VehicleFuel).Value);
    }

    /// <summary>
    /// An answer describes the registration it looked up. One that lands after
    /// staff corrected the registration, complete or not-found, is kept as an
    /// observation and leaves the current vehicle's facts, its Vehicle type and
    /// the report as they stand.
    /// </summary>
    [Theory]
    [InlineData(VehicleLookupOutcome.Current)]
    [InlineData(VehicleLookupOutcome.NotFound)]
    public async Task ALateAnswerForAPreviousRegistrationLeavesTheCurrentFacts(VehicleLookupOutcome outcome)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {"vehicle_registration"}, {"confirmed"}, {"text"}, {CorrectedRegistration}, {"staff_correction"}, {"staff"}, {"staff case-data correction"}, {"case-data-edit"}, {1}, {"staff"}, {FixedUtcNow})");
        }
        await RecordLookupAsync(database, caseId, registration: CorrectedRegistration);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: "N1",
            engineCapacityCc: null,
            colour: "RED",
            clearMot: true,
            outcome: outcome,
            registration: FixtureRegistration,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        var rows = await DerivedFactRowsAsync(database, caseId);
        Assert.Equal(FixtureDerivedFacts.Length, rows.Count);
        foreach (var (path, value) in FixtureDerivedFacts)
        {
            var row = Assert.Single(rows, item => item.FieldPath == path);
            Assert.Equal(value, row.Value);
            Assert.Equal(FixedUtcNow, row.RecordedAtUtc);
        }
        Assert.Equal("car", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM VehicleLookupObservations WHERE Registration = '{FixtureRegistration}' AND WorkItemId IN (SELECT WorkItemId FROM VehicleLookupRequests WHERE CaseId = '{caseId:D}')"));
    }

    /// <summary>
    /// The lookup's own facts describe the vehicle it looked up, so a staff
    /// save that changes the registration removes them in its own transaction
    /// and stales the report that printed them. A lookup of the new
    /// registration records them again.
    /// </summary>
    [Fact]
    public async Task AStaffRegistrationChangeClearsTheLookupsOwnFacts()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "registration-change-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(
                    caseId,
                    version,
                    Staff,
                    "registration-change",
                    "Registration corrected",
                    lease.Token)
                {
                    // The looked-up mileage and year as the page shows them: an
                    // emptied box would record a clear.
                    ClearVehicleData = true,
                    Vehicle = new(
                        CorrectedRegistration,
                        "RENAULT",
                        "CAPTUR",
                        new CaseWorkspaceOdometer(
                            MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles!.Value,
                            CaseOdometerUnit.Miles,
                            null),
                        null,
                        "2016")
                },
                CancellationToken.None);
        }

        Assert.Empty(await DerivedFactRowsAsync(database, caseId));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName IN ('vehicle_mileage', 'vehicle_mileage_unit')"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WorkMileageDecisions WHERE Decision = 'Withdrawn' AND CandidateId IN (SELECT Id FROM WorkMileageCandidates WHERE WorkId = '{caseId:D}')"));
        // A confirmed registration change clears the Vehicle type too.
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));

        await RecordLookupAsync(
            database,
            caseId,
            registration: CorrectedRegistration,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        Assert.Equal(FixtureDerivedFacts.Length, (await DerivedFactRowsAsync(database, caseId)).Count);
    }

    /// <summary>
    /// A lookup that lands while staff edit fills the Vehicle type under their lease (operator,
    /// 6 October 2026). Their Save posts every control from the version the page read: the
    /// Vehicle type it still shows as before the fill is not their answer, so the fill stands; a
    /// different type would overwrite what the lookup wrote unseen, so that Save is refused.
    /// </summary>
    [Theory]
    [InlineData("pre-fill", "", true)]
    [InlineData("other", "van", false)]
    public async Task ASaveBehindALookupFillKeepsTheFillOrIsRefused(
        string row,
        string postedVehicleType,
        bool lands)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, 0, Staff, $"fill-behind-save-lease-{row}"),
            CancellationToken.None);

        await RecordLookupAsync(database, caseId);
        Assert.Equal(1L, await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal("car", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));

        var save = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                0,
                Staff,
                $"fill-behind-save-{row}",
                "Saved the page read before the lookup",
                lease.Token)
            {
                Vehicle = new(
                    FixtureRegistration,
                    "RENAULT",
                    "CAPTUR",
                    null,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.VehicleType] = postedVehicleType
                    })
            },
            CancellationToken.None);

        if (lands)
        {
            var saved = await save;
            Assert.Equal(2, saved.Version);
            // The mileage box the page showed empty before the lookup filled it
            // posts empty: that is not staff emptying it, so the fill stands.
            Assert.False(saved.Data.Vehicle.Mileage.Cleared);
            Assert.NotNull(saved.Data.Vehicle.Mileage.Fact);
            Assert.Equal(0, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND ValueKind = 'confirmed' AND Value = ''"));
        }
        else
        {
            await Assert.ThrowsAsync<CaseVersionConflictException>(() => save);
            Assert.Equal(1L, await database.ScalarAsync<long>(
                $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        }

        Assert.Equal("car", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal(ActorKind.Automation.ToString(), await database.ScalarAsync<string>(
            $"SELECT RecordedByKind FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
    }

    /// <summary>
    /// Get valuation's VIN lands while staff edit, under their lease (operator, 7 October 2026).
    /// Their Save posts the empty VIN the page still shows: that is not their answer, so the fill
    /// stands; a different VIN would overwrite what Glass's wrote unseen, so that Save is refused.
    /// </summary>
    [Theory]
    [InlineData("pre-fill", "", true)]
    [InlineData("other", "TESTPRE0A1B2C3D45", false)]
    public async Task ASaveBehindAGlassVinFillKeepsTheFillOrIsRefused(
        string row,
        string postedVin,
        bool lands)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using var scope = database.CreateAsyncScope();
        var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
            new(caseId, 0, Staff, $"vin-behind-save-lease-{row}"),
            CancellationToken.None);

        await scope.ServiceProvider.GetRequiredService<IFillGlassVin>().FillAsync(
            Staff, caseId, CaseWorkSelector.Current, GlassVin, FixtureRegistration, CancellationToken.None);
        Assert.Equal(1L, await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(GlassVinFillWriter.EventType, await database.ScalarAsync<string>(
            $"SELECT EventType FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND AfterVersion = 1"));

        var save = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                0,
                Staff,
                $"vin-behind-save-{row}",
                "Saved the page read before the VIN",
                lease.Token)
            {
                Vehicle = new(
                    FixtureRegistration,
                    null,
                    null,
                    null,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.VehicleVin] = postedVin
                    })
            },
            CancellationToken.None);

        if (lands)
        {
            var saved = await save;
            Assert.Equal(2, saved.Version);
        }
        else
        {
            await Assert.ThrowsAsync<CaseVersionConflictException>(() => save);
            Assert.Equal(1L, await database.ScalarAsync<long>(
                $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        }

        Assert.Equal(GlassVin, await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleVin}'"));
        Assert.Equal(GlassVinFillPolicy.RecorderId, await database.ScalarAsync<string>(
            $"SELECT RecordedBy FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleVin}'"));
    }

    /// <summary>
    /// Glass's VIN fills only an empty VIN: one already on the Case stands, whoever recorded it,
    /// and the Case does not move (operator, 7 October 2026).
    /// </summary>
    [Theory]
    [InlineData("staff", nameof(ActorKind.Staff))]
    [InlineData("automation", nameof(ActorKind.Automation))]
    public async Task AGlassVinNeverReplacesAVinTheCaseHolds(string row, string recordedByKind)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleVin}, {"TESTPRE0A1B2C3D45"}, {recordedByKind}, {row}, {FixedUtcNow})");
        }
        await using var scope = database.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IFillGlassVin>().FillAsync(
            Staff, caseId, CaseWorkSelector.Current, GlassVin, FixtureRegistration, CancellationToken.None);

        Assert.Equal("TESTPRE0A1B2C3D45", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleVin}'"));
        Assert.Equal(0L, await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task ALookupReplacesAnotherRecordersValueOnItsOwnFact()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleColour}, {"Green"}, {ActorKind.Automation.ToString()}, {"automation"}, {FixedUtcNow})");
        }

        await RecordLookupAsync(database, caseId, recordedAtUtc: FixedUtcNow.AddMinutes(1));

        var colour = Assert.Single(
            await DerivedFactRowsAsync(database, caseId),
            item => item.FieldPath == AssessmentVocabulary.VehicleColour);
        Assert.Equal("BLUE", colour.Value);
        Assert.Equal("vehicle-lookup", colour.RecordedBy);
    }

    [Fact]
    public async Task AStaffRecordedVehicleTypeSurvivesRelookup()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        await using (var context = await database.CreateContextAsync())
        {
            var vehicleType = await context.CaseAssessmentFields.SingleAsync(
                item => item.WorkId == caseId
                        && item.FieldPath == AssessmentVocabulary.VehicleType);
            vehicleType.RecordedByKind = ActorKind.Staff.ToString();
            vehicleType.RecordedBy = "staff";
            vehicleType.RecordedAtUtc = FixedUtcNow;
            await context.SaveChangesAsync();
        }

        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: "N1",
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        Assert.Equal("car", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal("staff", await database.ScalarAsync<string>(
            $"SELECT RecordedBy FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
    }

    [Fact]
    public async Task ALookupRecordedVehicleTypeIsRestampedOnlyWhenTheCodeChanges()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);

        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: "M1",
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        Assert.Equal(FixedUtcNow, await database.ScalarAsync<DateTimeOffset>(
            $"SELECT RecordedAtUtc FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));

        var changedAtUtc = FixedUtcNow.AddMinutes(2);
        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: "N1",
            recordedAtUtc: changedAtUtc);

        Assert.Equal("van", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal(changedAtUtc, await database.ScalarAsync<DateTimeOffset>(
            $"SELECT RecordedAtUtc FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
    }

    [Fact]
    public async Task ALookupWithNoVehicleTypeClassificationWritesNothing()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: null,
            wheelplan: null,
            revenueWeightKg: null);

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
    }

    /// <summary>
    /// QCL26005-p: a Prius the lookup once called a van. A whole answer that no
    /// longer classifies the vehicle withdraws the lookup's own type, so staff
    /// pick it (operator, 5 November 2026).
    /// </summary>
    [Fact]
    public async Task AnAnswerThatNoLongerClassifiesWithdrawsTheLookupsOwnType()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId, typeApproval: "N1");

        await RecordLookupAsync(
            database,
            caseId,
            typeApproval: null,
            revenueWeightKg: 1_635,
            recordedAtUtc: FixedUtcNow.AddMinutes(1));

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
    }

    /// <summary>
    /// A Case whose instruction lacked only its vehicle make, model and mileage
    /// is complete once the lookup fills them, and with its images present it
    /// moves from Not ready to Review on its own. One staff had returned to
    /// Not ready is left there for them.
    /// </summary>
    [Theory]
    [InlineData(false, CaseLifecycleState.Review)]
    [InlineData(true, CaseLifecycleState.NotReady)]
    public async Task ALookupThatAnswersTheLastRequiredItemsCompletesTheInstruction(
        bool returnedByStaff, CaseLifecycleState expected)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await WaitAtNotReadyAsync(database, caseId, snapshot =>
        {
            snapshot.CompletenessPolicySatisfied = returnedByStaff;
            CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.IncidentDate, CaseDataCodes.Fact, "2026-08-01");
        });

        await RecordLookupAsync(database, caseId);

        Assert.True(await database.ScalarAsync<bool>(
            $"SELECT InstructionComplete FROM Cases WHERE Id = '{caseId:D}'"));
        Assert.Equal(expected.ToString(), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// The write that fills the last item a Case waits for moves it, whichever
    /// item it is. Neither brings a mileage, which this profile does not ask
    /// for: a photo link fills the date, and a lookup fills the model while its
    /// history refutes the mileage the Case had.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLastItemMovesTheCaseInItsOwnWrite(bool photoLink)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await WorkflowProfileTestData.ChangeStartingProfilesAsync(context, profile => profile.RequireVehicleMileage = false);
            context.CaseDueWork.Add(new()
            {
                CaseId = caseId,
                MissingMaterialReason = "Waiting for the last item",
                State = nameof(CaseDueWorkState.Scheduled),
                NextChaseAtUtc = FixedUtcNow.AddDays(7)
            });
            await context.SaveChangesAsync();
        }
        await WaitAtNotReadyAsync(database, caseId, snapshot =>
        {
            CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.VehicleMake, CaseDataCodes.Fact, "RENAULT");
            var (field, value) = photoLink
                ? (CaseDataFieldNames.VehicleModel, "CAPTUR")
                : (CaseDataFieldNames.IncidentDate, "2026-08-01");
            CaseReadinessTestData.Set(snapshot, field, CaseDataCodes.Fact, value);
        });

        if (photoLink)
        {
            await FillFromPhotoLinkAsync(CaseDataFieldNames.IncidentDate, "2026-08-01");
        }
        else
        {
            await FillFromPhotoLinkAsync(CaseDataFieldNames.VehicleMileage, "50000");
            Assert.Equal(nameof(CaseLifecycleState.NotReady), await database.ScalarAsync<string>(
                $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
            await RecordLookupAsync(database, caseId, motHistory:
                [new(new DateOnly(2026, 8, 1), "PASSED", null, 100_000, VehicleMileageUnit.Miles)]);
        }

        await using var after = await database.CreateContextAsync();
        var workflow = await after.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case).Include(item => item.DueWork)
            .SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(nameof(CaseLifecycleState.Review), workflow.State);
        Assert.Equal(nameof(CaseDueWorkState.Stopped), workflow.DueWork!.State);
        Assert.False(workflow.Case.InstructionComplete);
        var snapshot = await EfCaseDataStore.SnapshotQuery(after, tracking: false).SingleAsync(item => item.WorkId == caseId);
        Assert.True(snapshot.CompletenessPolicySatisfied);
        Assert.Equal("Vehicle mileage", Assert.Single(CaseInstructionCompleteness.Missing(snapshot)));

        async Task FillFromPhotoLinkAsync(string field, string value)
        {
            await using var scope = database.CreateAsyncScope();
            var filled = await new EfPhotoCaptureCaseWriter(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(), new PhotoTestClock())
                .FillEmptyFieldsAsync(
                    caseId,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [field] = value },
                    Guid.NewGuid(),
                    "photo link",
                    CancellationToken.None);
            Assert.Contains(field, filled);
        }
    }

    /// <summary>
    /// Puts the Case at Not ready for the first time, its instruction
    /// incomplete: it has its claimant, claim number, registration and
    /// address, and what <paramref name="change"/> adds.
    /// </summary>
    private static async Task WaitAtNotReadyAsync(
        LocalDbTestDatabase database, Guid caseId, Action<CaseDataSnapshotEntity> change)
    {
        await using var context = await database.CreateContextAsync();
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleAsync(item => item.WorkId == caseId);
        snapshot.Work.Case.InstructionComplete = false;
        snapshot.CompletenessPolicySatisfied = false;
        CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.ClaimantName, CaseDataCodes.Fact, "Gap Fill Claimant");
        CaseReadinessTestData.Set(snapshot, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Fact, "GAP-2026-001");
        CaseReadinessTestData.Set(
            snapshot, CaseDataFieldNames.InspectionAddress, CaseDataCodes.Fact, "1 Example Street, Exampleton");
        change(snapshot);
        (await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State =
            nameof(CaseLifecycleState.NotReady);
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ALookupReplacesAnExtractedMakeAndModelRecordsHistoryStalesReportAndSurvivesSecondLookup()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"fact"}, {"text"}, {"Example Motors Saloon"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_model"}, {"fact"}, {"text"}, {"Saloon Trim"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_year"}, {"fact"}, {"text"}, {"2018"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            // Match every other printed fact (mileage, unit, vehicle type and
            // lookup-derived assessment facts) so only the replaced make and
            // model can stale the current report generation.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_mileage"}, {"fact"}, {"integer"}, {"132389"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_mileage_unit"}, {"fact"}, {"text"}, {"Miles"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleType}, {"car"}, {ActorKind.Staff.ToString()}, {"staff"}, {FixedUtcNow})");
            await SeedFixtureDerivedFactsAsync(context, caseId);
        }
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        // Runs as the Worker's runtime role (UPDATE allowed, DELETE denied on CaseDataFields).
        await AsWorkerRuntimeRoleAsync(
            database,
            store => RecordLookupAsync(database, caseId, store: store));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make'"));
        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model'"));
        Assert.Equal("CAPTUR", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        // Only make and model replace extraction: year keeps "fills only empty fields".
        Assert.Equal("2018", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_year' AND ValueKind = 'fact'"));
        Assert.Equal("intake_evidence", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_year' AND ValueKind = 'fact'"));

        // Case page provenance reads Lookup for make and model.
        await using (var readScope = database.CreateAsyncScope())
        {
            var data = await readScope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
            Assert.NotNull(data);
            Assert.Equal("RENAULT", data.Vehicle.Make.Current?.Value);
            Assert.Equal(CaseDataSourceKind.VehicleLookup, data.Vehicle.Make.Current?.Source.Kind);
            Assert.Equal("CAPTUR", data.Vehicle.Model.Current?.Value);
            Assert.Equal(CaseDataSourceKind.VehicleLookup, data.Vehicle.Model.Current?.Source.Kind);
            Assert.Equal(CaseDataSourceKind.IntakeEvidence, data.Vehicle.Year.Current?.Source.Kind);
        }

        // Report freshness marks the current generation stale because make and model changed.
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));

        // ActionHistory preserves the replaced extracted facts; CaseWorkflowEvents records them for save reconciliation.
        var beforeJson = await database.ScalarAsync<string>(
            $"SELECT TOP (1) BeforeJson FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'vehicle_lookup_current' ORDER BY OccurredAtUtc DESC");
        using (var doc = JsonDocument.Parse(beforeJson))
        {
            var facts = doc.RootElement.GetProperty("facts").EnumerateArray().ToArray();
            Assert.Equal(2, facts.Length);
            Assert.Contains(facts, item =>
                item.GetProperty("fieldName").GetString() == CaseDataFieldNames.VehicleMake
                && item.GetProperty("value").GetString() == "Example Motors Saloon"
                && item.GetProperty("sourceKind").GetString() == CaseDataCodes.IntakeEvidence);
            Assert.Contains(facts, item =>
                item.GetProperty("fieldName").GetString() == CaseDataFieldNames.VehicleModel
                && item.GetProperty("value").GetString() == "Saloon Trim"
                && item.GetProperty("sourceKind").GetString() == CaseDataCodes.IntakeEvidence);
        }

        // A second lookup does not overwrite an earlier lookup's make or model.
        await RecordLookupAsync(
            database, caseId, make: "OTHERMAKE", model: "OTHERMODEL", recordedAtUtc: FixedUtcNow.AddMinutes(1));
        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("CAPTUR", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'vehicle_lookup_current' AND BeforeJson IS NULL"));
    }

    [Fact]
    public async Task ALookupNeverReplacesAStaffKeyedOrPrincipalApiMakeOrModel()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            // Staff-keyed on Create Case lands as a Fact with SourceKind = staff_correction;
            // a Principal API declaration lands as a Fact with SourceKind = principal_api.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"fact"}, {"text"}, {"STAFF MAKE"}, {"staff_correction"}, {"receipt-id"}, {"StaffCorrection:keyed by staff"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_model"}, {"fact"}, {"text"}, {"API MODEL"}, {"principal_api"}, {"receipt-id"}, {"PrincipalDeclaration:principal_api_declared_instruction"}, {"principal_api_declared_instruction"}, {1})");
        }

        await RecordLookupAsync(database, caseId);

        Assert.Equal("STAFF MAKE", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("staff_correction", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("API MODEL", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("principal_api", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
    }

    [Fact]
    public async Task ALookupThatReplacesEquivalentExtractedMakeAndModelUpdatesProvenanceWithoutStaling()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var (fieldName, valueType, value) in new[]
                     {
                         ("vehicle_make", "text", "RENAULT"),
                         ("vehicle_model", "text", "CAPTUR"),
                         ("vehicle_year", "text", "2018"),
                         ("vehicle_mileage", "integer", "132389"),
                         ("vehicle_mileage_unit", "text", "Miles")
                     })
            {
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {fieldName}, {"fact"}, {valueType}, {value}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            }
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleType}, {"car"}, {ActorKind.Staff.ToString()}, {"staff"}, {FixedUtcNow})");
            await SeedFixtureDerivedFactsAsync(context, caseId);
        }
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(database, caseId);

        // Provenance moves from extraction to Lookup, while identical printed
        // text leaves the current report generation fresh.
        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("CAPTUR", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
    }

    [Fact]
    public async Task ALookupNeverReplacesAMakeOrModelFilledFromAVehicleCapturePdf()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var receiptId = await database.ScalarAsync<Guid>(
            $"SELECT OriginIntakeReceiptId FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'");
        var assetId = Guid.NewGuid();
        await using (var scope = database.CreateAsyncScope())
        {
            var writer = new EfVehicleCaptureFill(
                scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                new PhotoTestClock(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<EfVehicleCaptureFill>.Instance);
            await writer.FillAsync(
                caseId,
                new Pegasus.Core.Intake.ThirdPartyReports.VehicleCaptureReading(
                    receiptId, assetId, "capture.pdf", FixtureRegistration, "CAPTURE MAKE", "CAPTURE MODEL", null, null, null),
                CancellationToken.None);
        }

        await RecordLookupAsync(database, caseId);

        Assert.Equal("CAPTURE MAKE", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal(Pegasus.Core.Intake.ThirdPartyReports.VehicleCaptureFill.PolicyKey, await database.ScalarAsync<string>(
            $"SELECT PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("CAPTURE MODEL", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal(Pegasus.Core.Intake.ThirdPartyReports.VehicleCaptureFill.PolicyKey, await database.ScalarAsync<string>(
            $"SELECT PolicyKey FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
    }

    [Fact]
    public async Task ExtractedFairwayMakeAndModelStandWhenLookupOmitsThemAndAreReplacedOnManualLookup()
    {
        var fairway = """
            New INSTRUCTIONS:
            Date: 02 June 2026
            Our Ref: 00001-01
            Our Insured: Name: Example Claimant
            Address: 1 Example Road, Exampleton EX1 1EX
            Accident Date: 01 June 2026 Time: 10:00
            Vehicle Registration Number: AB12CDE
            Make/Model: Example Motors Saloon Damage:
            Accident Location: High Street
            Circumstance: Example account.
            Third Party Name Example Third Party
            Third Party Reg: BB22BBB Example Van
            Inspection Location:
            Example Garage, Exampleton EX1 1EX
            Should you have any query relating to the attached please kindly respond to Info@fairwaylegal.co.uk
            """;
        var extracted = new FwInstructionExtractionPolicy().Extract(
            new IntakeSourceReadResult(
                IntakeSourceReadStatus.Readable,
                [new IntakeContentFragment(IntakeEvidenceSource.EmailBody, "FW message part 1", fairway)],
                [],
                [],
                RequiresOcr: false),
            new InstructionExtractionTiming(2026, 6, 2, 10, 0, 0, TimeSpan.Zero),
            new EstablishedPrincipalContext("FW", FwInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
        var extractedMake = Assert.IsType<InstructionDraft>(extracted.InstructionDraft).VehicleMake;
        Assert.NotNull(extractedMake);
        Assert.Equal("Example Motors Saloon", extractedMake);

        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"fact"}, {"text"}, {extractedMake}, {"intake_evidence"}, {"instruction.eml"}, {"EmailBody:FW message part 1"}, {FwInstructionExtractionPolicy.Key}, {FwInstructionExtractionPolicy.Version})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_model"}, {"fact"}, {"text"}, {"Saloon Trim"}, {"intake_evidence"}, {"instruction.eml"}, {"EmailBody:FW message part 1"}, {FwInstructionExtractionPolicy.Key}, {FwInstructionExtractionPolicy.Version})");
        }

        // NotFound answers no make or model: both extracted values stand cleanly without "Damage".
        await RecordLookupAsync(database, caseId, outcome: VehicleLookupOutcome.NotFound);
        Assert.Equal("Example Motors Saloon", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("Saloon Trim", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));

        // DVLA-only answer supplies Make without Model: Make is replaced, Model still stands.
        await RecordLookupAsync(
            database, caseId, make: "RENAULT", model: null, recordedAtUtc: FixedUtcNow.AddMinutes(1));
        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("Saloon Trim", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("intake_evidence", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));

        // A manual "Look up DVLA & MOT" returning both Make and Model replaces the remaining extracted Model.
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");
        Guid manualWorkItemId;
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "manual-lookup-lease"),
                CancellationToken.None);
            var requested = await scope.ServiceProvider.GetRequiredService<IRequestVehicleLookupStore>()
                .RequestAsync(
                    new RequestVehicleLookupCommand(
                        caseId, version, FixtureRegistration, Staff, "manual-lookup-rerun", lease.Token),
                    CancellationToken.None);
            manualWorkItemId = requested.WorkItemId;
        }
        await using (var scope = database.CreateAsyncScope())
        {
            var manualNow = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
            var workStore = scope.ServiceProvider.GetRequiredService<IVehicleLookupWorkStore>();
            var claimed = Assert.IsType<VehicleLookupWorkItem>(
                await workStore.ClaimProcessingAsync(
                    manualWorkItemId, manualNow, TimeSpan.FromMinutes(5), CancellationToken.None));
            var manualResult = new VehicleLookupResult(
                FixtureRegistration,
                VehicleLookupOutcome.Current,
                "offline-replay",
                "fixture-v1",
                $"manual-lookup-{manualWorkItemId:N}",
                manualNow,
                manualNow,
                manualNow,
                new("OTHERMAKE", "CAPTUR", 2016, 1_461, "DIESEL", "M1", "2 AXLE RIGID BODY", 1_800, Colour: "BLUE", TaxDueDate: FixtureTaxDueDate),
                FixtureMotHistory(),
                null);
            await workStore.RecordOutcomeAsync(
                manualWorkItemId,
                claimed.LeaseToken!,
                VehicleLookupProcessedOutcome.Derive(manualResult),
                VehicleLookupWorkState.Completed,
                null,
                manualNow,
                CancellationToken.None);
        }

        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("CAPTUR", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
        Assert.Equal("vehicle_lookup", await database.ScalarAsync<string>(
            $"SELECT SourceKind FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'fact'"));
    }

    [Fact]
    public async Task AnOpenEditSaveAfterLookupReplacesExtractedMakeAndModelKeepsTheLookupsValues()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"fact"}, {"text"}, {"Example Motors Saloon"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_model"}, {"fact"}, {"text"}, {"Saloon Trim"}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
        }
        var versionBeforeLookup = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        string leaseToken;
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, versionBeforeLookup, Staff, "open-edit-before-lookup-lease"),
                CancellationToken.None);
            leaseToken = lease.Token;
        }

        await RecordLookupAsync(database, caseId);

        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, versionBeforeLookup, Staff, "open-edit-save-after-replace", null, leaseToken)
                {
                    MileageTyped = true,
                    Vehicle = new(
                        FixtureRegistration,
                        "Example Motors Saloon",
                        "Saloon Trim",
                        new CaseWorkspaceOdometer(65_000, CaseOdometerUnit.Miles, null),
                        null,
                        null)
                },
                CancellationToken.None);
        }

        await using var readScope = database.CreateAsyncScope();
        var data = await readScope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.Equal("RENAULT", data.Vehicle.Make.Current?.Value);
        Assert.Equal(CaseDataSourceKind.VehicleLookup, data.Vehicle.Make.Current?.Source.Kind);
        Assert.Equal("CAPTUR", data.Vehicle.Model.Current?.Value);
        Assert.Equal(CaseDataSourceKind.VehicleLookup, data.Vehicle.Model.Current?.Source.Kind);
        Assert.Equal(65_000, data.Vehicle.Mileage.Current?.Value);
    }

    [Fact]
    public async Task AStaffConfirmedModelOutranksTheLookupsOwn()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {"vehicle_model"}, {"confirmed"}, {"text"}, {"CLIO"}, {"staff_correction"}, {"staff"}, {"staff case-data correction"}, {"case-data-edit"}, {1}, {"staff"}, {FixedUtcNow})");
        }

        await RecordLookupAsync(database, caseId);

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model'"));
        Assert.Equal("CLIO", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_model' AND ValueKind = 'confirmed'"));
    }

    /// <summary>
    /// A make staff emptied stays empty: staff retype a value to bring
    /// one back, and a later lookup answer does not fill it.
    /// </summary>
    [Fact]
    public async Task ALaterLookupDoesNotFillAMakeStaffEmptied()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        await using (var scope = database.CreateAsyncScope())
        {
            var shown = await scope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
            Assert.NotNull(shown);
            Assert.Equal("RENAULT", shown.Vehicle.Make.Current?.Value);
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "clear-make-lease"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "clear-make", "Make looked up for another vehicle", lease.Token)
                {
                    // Every other box as the page shows it; only the make is emptied.
                    Vehicle = new(
                        shown.Vehicle.Registration.Current?.Value,
                        null,
                        shown.Vehicle.Model.Current?.Value,
                        shown.Vehicle.Mileage.Current is { } mileage
                            ? new CaseWorkspaceOdometer(mileage.Value, CaseOdometerUnit.Miles, null)
                            : null,
                        null,
                        shown.Vehicle.Year.Current?.Value)
                },
                CancellationToken.None);
        }

        await RecordLookupAsync(database, caseId, recordedAtUtc: FixedUtcNow.AddMinutes(1));

        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make'"));
        Assert.Equal(string.Empty, await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'confirmed'"));
        await using var readScope = database.CreateAsyncScope();
        var data = await readScope.ServiceProvider.GetRequiredService<ICaseDataQueries>()
            .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.NotNull(data);
        Assert.True(data.Vehicle.Make.Cleared);
        Assert.Null(data.Vehicle.Make.Current);
        Assert.Equal("CAPTUR", data.Vehicle.Model.Current?.Value);
    }

    [Fact]
    public async Task ASecondLookupDoesNotDuplicateOrOverwriteTheFirst()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        var first = MotMileagePackage.Estimate(FixtureMotHistory(), FixtureRetrievedOn).Miles;

        await RecordLookupAsync(database, caseId);
        await RecordLookupAsync(database, caseId, mileage: 999_999);

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage'"));
        Assert.Equal(first?.ToString(CultureInfo.InvariantCulture), await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
    }

    [Fact]
    public async Task ALookupClearsASuggestionAnEarlierLookupLeftBehind()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            // The shape every estate case carried before the fill replaced the
            // suggestion chip; the migration promotes these, and a re-run must
            // not leave one orphaned behind the value that now outranks it.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"suggestion"}, {"text"}, {"RENAULT"}, {"vehicle_lookup"}, {Guid.NewGuid().ToString("D")}, {"offline-replay/fixture-v1"}, {"vehicle-lookup-gap-fill"}, {1})");
        }

        await RecordLookupAsync(database, caseId);

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND ValueKind = 'suggestion'"));
        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
    }

    /// <summary>
    /// A filled field is a frozen report input — the vehicle block reads the
    /// make, model, year, mileage and unit — so the fill stales the Case's
    /// current generation inside the same transaction that writes it. Only
    /// the current one moves: a superseded generation keeps what it issued.
    /// </summary>
    [Fact]
    public async Task ALookupThatChangesReportsVehicleFactsStalesTheCurrentGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var (currentId, supersededId) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(database, caseId);

        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("Stale", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{supersededId:D}'"));
        Assert.Equal(1, await StaleRowCountAsync(database, caseId));
        Assert.Equal(
            CaseReportStaleReasons.AssessmentFactsChanged,
            await database.ScalarAsync<string>(
                $"SELECT Reason FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'case_report_generation_stale'"));
    }

    [Fact]
    public async Task ALookupThatChangesNoReportsVehicleFactsStalesNoGeneration()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            // Every field the fill could reach is already protected (make and
            // model confirmed by staff; year and mileage extracted), so the
            // lookup records its observation and changes nothing the report
            // stands on.
            foreach (var (fieldName, value) in new[]
                     {
                         ("vehicle_make", "MAZDA"),
                         ("vehicle_model", "CX-5")
                     })
            {
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion, ConfirmedByActor, ConfirmedAtUtc) VALUES ({caseId}, {fieldName}, {"confirmed"}, {"text"}, {value}, {"staff_correction"}, {"staff"}, {"staff case-data correction"}, {"case-data-edit"}, {1}, {"staff"}, {FixedUtcNow})");
            }
            foreach (var (fieldName, valueType, value) in new[]
                     {
                         ("vehicle_year", "text", "2018"),
                         ("vehicle_mileage", "integer", "132389"),
                         ("vehicle_mileage_unit", "text", "Miles")
                     })
            {
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {fieldName}, {"fact"}, {valueType}, {value}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
            }
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleType}, {"car"}, {ActorKind.Staff.ToString()}, {"staff"}, {FixedUtcNow})");
            await SeedFixtureDerivedFactsAsync(context, caseId);
        }

        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(database, caseId);

        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
    }

    [Fact]
    public async Task ALookupThatPromotesAnEquivalentReportsVehicleFactDoesNotStale()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_make"}, {"suggestion"}, {"text"}, {"RENAULT"}, {"vehicle_lookup"}, {Guid.NewGuid().ToString("D")}, {"offline-replay/fixture-v1"}, {"vehicle-lookup-gap-fill"}, {1})");
            foreach (var (fieldName, valueType, value) in new[]
                     {
                         ("vehicle_model", "text", "CAPTUR"),
                         ("vehicle_year", "text", "2016"),
                         ("vehicle_mileage", "integer", "121823"),
                         ("vehicle_mileage_unit", "text", "Miles")
                     })
            {
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {fieldName}, {"fact"}, {valueType}, {value}, {"vehicle_lookup"}, {"existing-lookup"}, {"offline-replay/fixture-v1"}, {"vehicle-lookup-gap-fill"}, {1})");
            }
            // The fixture's type approval would otherwise derive a Vehicle type,
            // and its answer would record the lookup's own facts; both are
            // printed assessment facts and would stale the report.
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {AssessmentVocabulary.VehicleType}, {"car"}, {ActorKind.Staff.ToString()}, {"staff"}, {FixedUtcNow})");
            await SeedFixtureDerivedFactsAsync(context, caseId);
        }
        var (currentId, _) = await SeedGenerationsAsync(database, caseId);

        await RecordLookupAsync(database, caseId);

        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT State FROM CaseReportGenerations WHERE Id = '{currentId:D}'"));
        Assert.Equal(0, await StaleRowCountAsync(database, caseId));
    }

    private static async Task<(Guid CurrentId, Guid SupersededId)> SeedGenerationsAsync(
        LocalDbTestDatabase database,
        Guid caseId)
    {
        await using var context = await database.CreateContextAsync();
        var currentId = Guid.NewGuid();
        var supersededId = Guid.NewGuid();
        context.AddRange(
            new CaseReportGenerationEntity
            {
                Id = supersededId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 0,
                SnapshotHash = new string('1', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "seed-generation-superseded"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = FixedUtcNow,
                Version = 1
            },
            new CaseReportGenerationEntity
            {
                Id = currentId,
                CaseId = caseId,
                WorkId = caseId,
                CaseVersion = 0,
                SnapshotHash = new string('2', 64),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, "seed-generation-current"),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = FixedUtcNow.AddMinutes(1),
                Version = 1
            });
        await context.SaveChangesAsync();
        await database.ExecuteAsync(
            $"UPDATE CaseReportGenerations SET SupersededById = '{Guid.NewGuid():D}' WHERE Id = '{supersededId:D}'");
        return (currentId, supersededId);
    }

    private static Task<int> StaleRowCountAsync(LocalDbTestDatabase database, Guid caseId) =>
        database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = 'case' AND AggregateId = '{caseId:D}' AND EventKind = 'case_report_generation_stale'");

    /// <summary>
    /// The fixture's own facts as an earlier lookup recorded them, so an answer
    /// that repeats them changes nothing the report prints.
    /// </summary>
    private static async Task SeedFixtureDerivedFactsAsync(PegasusDbContext context, Guid caseId)
    {
        foreach (var (path, value) in FixtureDerivedFacts)
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO CaseAssessmentFields (WorkId, FieldPath, Value, RecordedByKind, RecordedBy, RecordedAtUtc) VALUES ({caseId}, {path}, {value}, {ActorKind.Automation.ToString()}, {"vehicle-lookup"}, {FixedUtcNow})");
        }
    }

    private static async Task<List<CaseAssessmentFieldEntity>> DerivedFactRowsAsync(
        LocalDbTestDatabase database,
        Guid caseId)
    {
        string[] paths = [.. AssessmentVocabulary.LookupDerivedPaths];
        await using var context = await database.CreateContextAsync();
        return await context.CaseAssessmentFields
            .AsNoTracking()
            .Where(item => item.WorkId == caseId && paths.Contains(item.FieldPath))
            .ToListAsync();
    }

    /// <summary>
    /// The fill runs on the Worker, whose least-privilege role must be able to
    /// read the lookup's recorded facts (report freshness) and write the derived
    /// Vehicle type and the lookup's own facts. LocalDB tests otherwise run as
    /// dbo and never see a missing grant; Release 54 shipped exactly that gap.
    /// </summary>
    [Fact]
    public async Task TheWorkerRuntimeRoleCanRecordALookupAndWriteTheVehicleType()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);

        await AsWorkerRuntimeRoleAsync(
            database,
            store => RecordLookupAsync(database, caseId, typeApproval: "N1", store: store));

        Assert.Equal("RENAULT", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_make' AND ValueKind = 'fact'"));
        Assert.Equal("van", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleType}'"));
        Assert.Equal("BLUE", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleColour}'"));
    }

    [Fact]
    public async Task ANewLookupOfferUsesItsInMemoryHistoryWithoutReadingTheObservationTable()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_lookup_no_read] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_lookup_no_read];
            DENY SELECT ON OBJECT::[dbo].[VehicleLookupObservations] TO [pegasus_test_lookup_no_read];
            """);
        await database.AsDatabaseUserAsync("pegasus_test_lookup_no_read",
            connection => RecordLookupAsync(database, caseId,
                store: new EfVehicleLookupWorkStore(new ConnectedContextFactory(connection))));
        await using var context = await database.CreateContextAsync();
        Assert.True(await context.WorkMileageCandidates.AnyAsync(item => item.WorkId == caseId
            && (item.SourceKind == "MotEstimate" || item.SourceKind == "ExactMot")));
    }

    [Fact]
    public async Task TheWorkerRuntimeRoleCanInferDashboardUnitFromRetainedLookupHistory()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var (receipt, reading) = await SeedDashboardReadingAsync(database, caseId, 125000, true);
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_dashboard_worker] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_dashboard_worker];
            """);
        await database.AsDatabaseUserAsync("pegasus_test_dashboard_worker", async connection =>
        {
            var sink = new EfDashboardMileageCandidateSink(new ConnectedContextFactory(connection), new PhotoTestClock());
            await sink.OfferAsync(receipt with { AcceptedCaseId = caseId },
                reading with { Unit = DashboardMileageUnit.Unknown }, default);
        });
        await using var context = await database.CreateContextAsync();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == reading.IntakeAssetId.ToString("D"));
        var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.NotNull(latest.ObservationId);
    }

    [Theory]
    [InlineData("no-history", false, "CannotCheck", "CannotCheck", "NotAReading", null, null, null)]
    [InlineData("both-fail", true, "Failed", "Failed", "LowerRank", 99000L, 100300L, "100000")]
    public async Task UnknownUnitDashboardRetainsItsExactCheckAndCaseState(
        string scenario, bool hasMot, string outcome, string verdict, string reason,
        long? floor, long? ceiling, string? caseMileage)
    {
        _ = scenario;
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history = hasMot
            ? [new(FixtureRetrievedOn, "PASSED", null, 100000, VehicleMileageUnit.Miles)] : [];
        await RecordLookupAsync(database, caseId, motHistory: history);
        var (receipt, reading) = await SeedDashboardReadingAsync(database, caseId, 5000, true);
        await using (var context = await database.CreateContextAsync())
        {
            var retained = await context.DashboardMileageReadings.SingleAsync(item => item.IntakeAssetId == reading.IntakeAssetId);
            retained.Unit = "Unknown";
            await context.SaveChangesAsync();
        }
        await using (var scope = database.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDashboardMileageCandidateSink>().OfferAsync(
                receipt with { AcceptedCaseId = caseId }, reading with { Unit = DashboardMileageUnit.Unknown }, default);
        }
        await using var after = await database.CreateContextAsync();
        var candidate = await after.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == reading.IntakeAssetId.ToString("D"));
        Assert.Equal("Dashboard", candidate.SourceKind);
        Assert.Equal(5000, candidate.Value);
        Assert.Null(candidate.Unit);
        Assert.Null(candidate.Registration);
        var decision = await after.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal(1, decision.Sequence);
        Assert.Equal("Held", decision.Decision);
        Assert.Equal(reason, decision.DecisionReason);
        Assert.Equal(outcome, decision.CheckOutcome);
        Assert.Equal(verdict, decision.CheckVerdict);
        Assert.Equal("AmbiguousUnit", decision.CheckReason);
        Assert.Equal(floor, decision.FloorMiles);
        Assert.Equal(ceiling, decision.CeilingMiles);
        var observation = await after.VehicleLookupObservations.SingleAsync(item => item.Registration == FixtureRegistration);
        Assert.Equal(observation.Id, decision.ObservationId);
        var fields = await after.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(caseMileage, CaseDataFieldValues.Accepted(fields, CaseDataFieldNames.VehicleMileage));

        await RecordLookupAsync(database, caseId, motHistory: history, recordedAtUtc: FixedUtcNow.AddMinutes(1));
        await using var rechecked = await database.CreateContextAsync();
        var retainedCandidate = await rechecked.WorkMileageCandidates.SingleAsync(item => item.Id == candidate.Id);
        Assert.Null(retainedCandidate.Unit);
        var recheck = await rechecked.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.Equal(2, recheck.Sequence);
        Assert.Equal("Held", recheck.Decision);
        Assert.Equal(reason, recheck.DecisionReason);
        Assert.Equal(outcome, recheck.CheckOutcome);
        Assert.Equal(verdict, recheck.CheckVerdict);
        Assert.Equal("AmbiguousUnit", recheck.CheckReason);
        Assert.Equal(floor, recheck.FloorMiles);
        Assert.Equal(ceiling, recheck.CeilingMiles);
        var recheckObservation = await rechecked.VehicleLookupObservations.Where(item => item.Registration == FixtureRegistration)
            .OrderByDescending(item => item.RecordedAtUtc).FirstAsync();
        Assert.Equal(recheckObservation.Id, recheck.ObservationId);
        var recheckedFields = await rechecked.CaseDataFields.Where(item => item.WorkId == caseId).ToListAsync();
        Assert.Equal(caseMileage, CaseDataFieldValues.Accepted(recheckedFields, CaseDataFieldNames.VehicleMileage));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerCanOfferCaptureMileageAgainstRetainedHistory(bool photoLink)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var receiptId = await database.ScalarAsync<Guid>(
            $"SELECT OriginIntakeReceiptId FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'");
        var assetId = Guid.NewGuid();
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_capture_worker] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_capture_worker];
            """);
        await database.AsDatabaseUserAsync("pegasus_test_capture_worker", async connection =>
        {
            var factory = new ConnectedContextFactory(connection);
            if (photoLink)
            {
                var writer = new EfPhotoCaptureCaseWriter(factory, new PhotoTestClock());
                await writer.FillEmptyFieldsAsync(caseId,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [CaseDataFieldNames.VehicleMileage] = "125000" },
                    assetId, "photo link", default);
            }
            else
            {
                var writer = new EfVehicleCaptureFill(factory, new PhotoTestClock(),
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<EfVehicleCaptureFill>.Instance);
                await writer.FillAsync(caseId, new Pegasus.Core.Intake.ThirdPartyReports.VehicleCaptureReading(
                    receiptId, assetId, "capture.pdf", FixtureRegistration, null, null, null, 125000, null), default);
            }
        });
        await using var context = await database.CreateContextAsync();
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId
            && item.SourceIdentity == assetId.ToString("D"));
        var latest = await context.WorkMileageDecisions.Where(item => item.CandidateId == candidate.Id)
            .OrderByDescending(item => item.Sequence).FirstAsync();
        Assert.NotNull(latest.ObservationId);
    }

    /// <summary>
    /// A complete answer that no longer carries one of the lookup's own facts
    /// deletes its row, so the Worker's role needs DELETE on the assessment
    /// fields, which dbo would never miss.
    /// </summary>
    [Fact]
    public async Task TheWorkerRuntimeRoleCanClearALookupDerivedFact()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);

        await AsWorkerRuntimeRoleAsync(
            database,
            store => RecordLookupAsync(
                database,
                caseId,
                engineCapacityCc: null,
                recordedAtUtc: FixedUtcNow.AddMinutes(1),
                store: store));

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = '{AssessmentVocabulary.VehicleEngineCc}'"));
    }

    /// <summary>
    /// Records through a work store whose connection runs as a member of the
    /// Worker's runtime role rather than as dbo.
    /// </summary>
    private static async Task AsWorkerRuntimeRoleAsync(
        LocalDbTestDatabase database,
        Func<IVehicleLookupWorkStore, Task> record)
    {
        await database.ExecuteAsync("""
            CREATE USER [pegasus_test_lookup_worker] WITHOUT LOGIN;
            ALTER ROLE [pegasus_worker_runtime_role] ADD MEMBER [pegasus_test_lookup_worker];
            """);
        await database.AsDatabaseUserAsync(
            "pegasus_test_lookup_worker",
            connection => record(new EfVehicleLookupWorkStore(new ConnectedContextFactory(connection))));
    }


    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ExistingEstimateEnvelopesStillRead(int version)
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        var json = version switch { 1 => LegacyMileageV1, 2 => LegacyMileageV2, _ => LegacyMileageV3 };
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE VehicleLookupObservations SET MileageEstimateJson = {json}");
        }
        var estimate = Assert.IsType<MotMileageEstimate>((await LatestObservationAsync(database, caseId)).Estimate);
        Assert.Equal(version, estimate.Evidence.MethodVersion);
    }

    [Theory]
    [InlineData("on-limit", 0, true)]
    [InlineData("day-over", -1, false)]
    public async Task AFlatCarryUsesTheCalendarMonthReadingLimit(string row, int offsetDays, bool fills)
    {
        _ = row;
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var last = FixtureRetrievedOn.AddMonths(-18).AddDays(offsetDays);
        MotTestObservation[] history = [new(last, "PASSED", null, 30_000, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: history);
        Assert.Equal(fills ? 1 : 0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        var observation = await LatestObservationAsync(database, caseId);
        Assert.Equal(
            fills ? null : (MotMileageNoFillReason?)MotMileageNoFillReason.ReadingOlderThanLimit,
            observation.EstimateNoFillReason);
    }

    [Fact]
    public async Task AFlatCarryIsExemptFromTheWidthLimitWithinTheReadingLimit()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        MotTestObservation[] history =
            [new(FixtureRetrievedOn.AddDays(-400), "PASSED", null, 30_000, VehicleMileageUnit.Miles)];
        await RecordLookupAsync(database, caseId, motHistory: history);
        Assert.Equal("30000", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
    }

    [Theory]
    [InlineData("wide", 334, false, "rangeWiderThanLimit")]
    [InlineData("within", 333, true, null)]
    [InlineData("old", 550, false, "readingOlderThanLimit")]
    public async Task TheEstimateFillUsesThePackageReason(string row, int days, bool fills, string? reason)
    {
        _ = row;
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        var last = FixtureRetrievedOn.AddDays(-days);
        MotTestObservation[] history =
        [
            new(last.AddDays(-365), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(last, "PASSED", null, 20_000, VehicleMileageUnit.Miles)
        ];
        await RecordLookupAsync(database, caseId, motHistory: history);
        Assert.Equal(fills ? 1 : 0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = 'vehicle_mileage' AND ValueKind = 'fact'"));
        if (reason is not null)
        {
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM VehicleLookupObservations WHERE JSON_VALUE(MileageEstimateJson, '$.noFillReason') = '{reason}'"));
        }
        else
        {
            Assert.Null((await LatestObservationAsync(database, caseId)).EstimateNoFillReason);
        }
    }

    /// <summary>
    /// A disposition keeps the no-fill reason recorded with the estimate. An
    /// estimate that filled the Case is not re-judged under later rules when
    /// staff replace its figure: here its stored range is widened past the
    /// width limit after it filled, and it still records no reason.
    /// </summary>
    [Fact]
    public async Task ADispositionKeepsTheRecordedNoFillReason()
    {
        await using var database = await CreateDatabaseAsync();
        var caseId = await SeedCaseAsync(database);
        await RecordLookupAsync(database, caseId);
        Assert.Null((await LatestObservationAsync(database, caseId)).EstimateNoFillReason);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlRawAsync(
                "UPDATE VehicleLookupObservations SET MileageEstimateJson = JSON_MODIFY(MileageEstimateJson, '$.estimate.high', 1000000)");
        }
        var version = await database.ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'");

        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, version, Staff, "staff-mileage-lease-kept-reason"),
                CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, version, Staff, "staff-mileage-kept-reason", null, lease.Token)
                {
                    Vehicle = new(
                        FixtureRegistration,
                        "RENAULT",
                        "CAPTUR",
                        new CaseWorkspaceOdometer(140_000, CaseOdometerUnit.Miles, null),
                        null,
                        "2016")
                },
                CancellationToken.None);
        }

        var observation = await LatestObservationAsync(database, caseId);
        Assert.NotNull(observation.EstimateDisposition);
        Assert.Null(observation.EstimateNoFillReason);
    }

    private const string LegacyMileageV1 = """
        {"version":1,"estimate":{"kind":"estimate","asOf":"2026-11-02","miles":77709,"low":70687,"high":85014,"abstentionReason":null,"methodKey":"mot-mileage-estimate","methodVersion":1,"evidence":{"methodKey":"mot-mileage-estimate","methodVersion":1,"observations":[{"testDate":"2020-12-18","testStatus":"FAILED","expiryDate":null,"mileage":29256,"mileageUnit":"miles"},{"testDate":"2020-12-19","testStatus":"PASSED","expiryDate":"2022-01-02","mileage":29256,"mileageUnit":"miles"},{"testDate":"2021-12-23","testStatus":"PASSED","expiryDate":"2023-01-02","mileage":35118,"mileageUnit":"miles"},{"testDate":"2023-01-11","testStatus":"PASSED","expiryDate":"2024-01-10","mileage":43912,"mileageUnit":"miles"},{"testDate":"2024-01-04","testStatus":"PASSED","expiryDate":"2025-01-10","mileage":50413,"mileageUnit":"miles"},{"testDate":"2024-12-04","testStatus":"PASSED","expiryDate":"2025-12-03","mileage":57002,"mileageUnit":"miles"},{"testDate":"2025-11-10","testStatus":"PASSED","expiryDate":"2026-12-03","mileage":70687,"mileageUnit":"miles"}],"setAsideObservations":[],"readings":[{"episodeStartedOn":"2020-12-18","observedOn":"2020-12-19","miles":29256,"setAsideReason":null},{"episodeStartedOn":"2021-12-23","observedOn":"2021-12-23","miles":35118,"setAsideReason":null},{"episodeStartedOn":"2023-01-11","observedOn":"2023-01-11","miles":43912,"setAsideReason":null},{"episodeStartedOn":"2024-01-04","observedOn":"2024-01-04","miles":50413,"setAsideReason":null},{"episodeStartedOn":"2024-12-04","observedOn":"2024-12-04","miles":57002,"setAsideReason":null},{"episodeStartedOn":"2025-11-10","observedOn":"2025-11-10","miles":70687,"setAsideReason":null}],"intervals":[{"startedOn":"2020-12-19","startMiles":29256,"endedOn":"2021-12-23","endMiles":35118,"days":369,"milesPerDay":15.886178861788618,"weight":124.04562383612662,"setAsideReason":null},{"startedOn":"2021-12-23","startMiles":35118,"endedOn":"2023-01-11","endMiles":43912,"days":384,"milesPerDay":22.901041666666668,"weight":151.0487528344671,"setAsideReason":null},{"startedOn":"2023-01-11","startMiles":43912,"endedOn":"2024-01-04","endMiles":50413,"days":358,"milesPerDay":18.15921787709497,"weight":185.87482219061167,"setAsideReason":null},{"startedOn":"2024-01-04","startMiles":50413,"endedOn":"2024-12-04","endMiles":57002,"days":335,"milesPerDay":19.66865671641791,"weight":228.33800186741362,"setAsideReason":null},{"startedOn":"2024-12-04","startMiles":57002,"endedOn":"2025-11-10","endMiles":70687,"days":341,"milesPerDay":40.131964809384165,"weight":341,"setAsideReason":null}],"segments":[{"readings":[{"observedOn":"2020-12-19","miles":29256},{"observedOn":"2021-12-23","miles":35118},{"observedOn":"2023-01-11","miles":43912},{"observedOn":"2024-01-04","miles":50413},{"observedOn":"2024-12-04","miles":57002},{"observedOn":"2025-11-10","miles":70687}],"milesPerDay":19.66865671641791,"holdouts":[{"observedOn":"2024-01-04","miles":50413,"days":358,"predictedMiles":52111,"errorMiles":-1698},{"observedOn":"2024-12-04","miles":57002,"days":335,"predictedMiles":56496,"errorMiles":506},{"observedOn":"2025-11-10","miles":70687,"days":341,"predictedMiles":63709,"errorMiles":6978}],"horizonDays":358}]},"nonProbabilistic":false},"disposition":null}
        """;
    private const string LegacyMileageV2 = """
        {"version":1,"estimate":{"kind":"estimate","asOf":"2026-11-06","miles":13040,"low":13040,"high":76940,"abstentionReason":null,"methodKey":"mot-mileage-estimate","methodVersion":2,"evidence":{"methodKey":"mot-mileage-estimate","methodVersion":2,"observations":[{"testDate":"2026-04-07","testStatus":"PASSED","expiryDate":"2027-04-06","mileage":13040,"mileageUnit":"miles"}],"setAsideObservations":[],"readings":[{"episodeStartedOn":"2026-04-07","observedOn":"2026-04-07","miles":13040,"setAsideReason":null}],"intervals":[],"segments":[{"readings":[{"observedOn":"2026-04-07","miles":13040}],"milesPerDay":null,"holdouts":[]}]},"nonProbabilistic":false},"disposition":null}
        """;
    private const string LegacyMileageV3 = """
        {"version":1,"estimate":{"kind":"qualifiedRange","asOf":"2026-11-26","miles":null,"low":0,"high":173174,"abstentionReason":null,"methodKey":"mot-mileage-estimate","methodVersion":3,"evidence":{"methodKey":"mot-mileage-estimate","methodVersion":3,"observations":[{"testDate":"2023-08-24","testStatus":"PASSED","expiryDate":"2024-08-23","mileage":50112,"mileageUnit":"miles"},{"testDate":"2023-10-23","testStatus":"PASSED","expiryDate":"2024-10-22","mileage":50165,"mileageUnit":"miles"},{"testDate":"2024-01-19","testStatus":"PASSED","expiryDate":"2025-01-18","mileage":50218,"mileageUnit":"kilometres"},{"testDate":"2024-06-11","testStatus":"PASSED","expiryDate":"2025-06-10","mileage":62941,"mileageUnit":"miles"},{"testDate":"2025-01-03","testStatus":"FAILED","expiryDate":null,"mileage":80390,"mileageUnit":"miles"},{"testDate":"2025-01-03","testStatus":"PASSED","expiryDate":"2026-01-02","mileage":80392,"mileageUnit":"miles"},{"testDate":"2025-12-30","testStatus":"PASSED","expiryDate":"2027-01-02","mileage":118888,"mileageUnit":"kilometres"},{"testDate":"2026-03-27","testStatus":"FAILED","expiryDate":null,"mileage":71456,"mileageUnit":"miles"},{"testDate":"2026-03-30","testStatus":"PASSED","expiryDate":"2027-03-29","mileage":71456,"mileageUnit":"miles"}],"setAsideObservations":[],"readings":[{"episodeStartedOn":"2023-08-24","observedOn":"2023-08-24","miles":50112,"setAsideReason":null},{"episodeStartedOn":"2023-10-23","observedOn":"2023-10-23","miles":50165,"setAsideReason":null},{"episodeStartedOn":"2024-01-19","observedOn":"2024-01-19","miles":31204,"setAsideReason":null},{"episodeStartedOn":"2024-06-11","observedOn":"2024-06-11","miles":62941,"setAsideReason":null},{"episodeStartedOn":"2025-01-03","observedOn":"2025-01-03","miles":null,"setAsideReason":"conflictingReadings"},{"episodeStartedOn":"2025-12-30","observedOn":"2025-12-30","miles":73874,"setAsideReason":null},{"episodeStartedOn":"2026-03-27","observedOn":"2026-03-30","miles":71456,"setAsideReason":"uncorroboratedDrop"}],"intervals":[{"startedOn":"2023-08-24","startMiles":50112,"endedOn":"2023-10-23","endMiles":50165,"days":60,"milesPerDay":0.8833333333333333,"weight":null,"setAsideReason":"shortSpan"},{"startedOn":"2023-10-23","startMiles":50165,"endedOn":"2024-01-19","endMiles":31204,"days":88,"milesPerDay":-215.4659090909091,"weight":null,"setAsideReason":"negativeDelta"},{"startedOn":"2024-01-19","startMiles":31204,"endedOn":"2024-06-11","endMiles":62941,"days":144,"milesPerDay":220.39583333333334,"weight":81.0485736314572,"setAsideReason":null},{"startedOn":"2024-06-11","startMiles":62941,"endedOn":"2025-12-30","endMiles":73874,"days":567,"milesPerDay":19.282186948853617,"weight":365,"setAsideReason":null},{"startedOn":"2025-12-30","startMiles":73874,"endedOn":"2026-03-30","endMiles":71456,"days":90,"milesPerDay":-26.866666666666667,"weight":null,"setAsideReason":"negativeDelta"}],"segments":[{"readings":[{"observedOn":"2023-08-24","miles":50112},{"observedOn":"2023-10-23","miles":50165}],"milesPerDay":null,"holdouts":[]},{"readings":[{"observedOn":"2024-01-19","miles":31204},{"observedOn":"2024-06-11","miles":62941},{"observedOn":"2025-12-30","miles":73874}],"milesPerDay":19.282186948853617,"holdouts":[{"observedOn":"2025-12-30","miles":73874,"days":567,"predictedMiles":187905,"errorMiles":-114031}]}],"lifetime":null},"nonProbabilistic":true},"disposition":null}
        """;

    private static async Task RecordLookupAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        long mileage = 121_823,
        string? typeApproval = "M1",
        string? wheelplan = "2 AXLE RIGID BODY",
        int? revenueWeightKg = 1_800,
        int? engineCapacityCc = 1_461,
        string? fuel = "DIESEL",
        string? colour = "BLUE",
        bool clearTax = false,
        bool clearMot = false,
        VehicleLookupOutcome outcome = VehicleLookupOutcome.Current,
        VehicleLookupFailure? failure = null,
        string registration = FixtureRegistration,
        DateTimeOffset? recordedAtUtc = null,
        IVehicleLookupWorkStore? store = null,
        IReadOnlyList<MotTestObservation>? motHistory = null,
        Func<VehicleLookupProcessedOutcome, VehicleLookupProcessedOutcome>? supplied = null,
        DateOnly? firstRegisteredOn = null,
        string? make = "RENAULT",
        string? model = "CAPTUR")
    {
        var now = recordedAtUtc ?? FixedUtcNow;
        var workItemId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO ExternalWorkItems (Id, CaseId, Kind, OperationKey, State, AttemptCount, DueAtUtc) VALUES ({workItemId}, {caseId}, {ExternalWorkKinds.VehicleLookup}, {$"gap-fill-{workItemId:N}"}, {"pending"}, {0}, {FixedUtcNow})");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO VehicleLookupRequests (WorkItemId, CaseId, Registration, OperationKey, RequestFingerprint, RequestedByKind, RequestedBySubjectId, RequestedByRolesJson, RequestedAtUtc, ResultingCaseVersion) VALUES ({workItemId}, {caseId}, {registration}, {$"gap-fill-{workItemId:N}"}, {new string('0', 64)}, {ActorKind.Automation.ToString()}, {"vehicle-lookup-reconciliation"}, {"[]"}, {FixedUtcNow}, {0L})");
        }

        await using var scope = database.CreateAsyncScope();
        var workStore = store ?? scope.ServiceProvider.GetRequiredService<IVehicleLookupWorkStore>();
        var claimed = Assert.IsType<VehicleLookupWorkItem>(
            await workStore.ClaimProcessingAsync(
                workItemId,
                FixedUtcNow,
                TimeSpan.FromMinutes(5),
                CancellationToken.None));
        // Both providers not finding the vehicle carries no evidence at all.
        VehicleDetails? vehicle = outcome is VehicleLookupOutcome.NotFound or VehicleLookupOutcome.Throttled
            or VehicleLookupOutcome.Unavailable or VehicleLookupOutcome.Failed
            ? null
            : new(
                make,
                model,
                2016,
                engineCapacityCc,
                fuel,
                typeApproval,
                wheelplan,
                revenueWeightKg,
                Colour: colour,
                TaxDueDate: clearTax ? null : FixtureTaxDueDate);
        IReadOnlyList<MotTestObservation> motTests = outcome is VehicleLookupOutcome.NotFound or VehicleLookupOutcome.Throttled
            or VehicleLookupOutcome.Unavailable or VehicleLookupOutcome.Failed
            ? []
            : motHistory ?? FixtureMotHistory(mileage, clearMot);
        var result = new VehicleLookupResult(
            registration,
            outcome,
            "offline-replay",
            "fixture-v1",
            $"gap-fill-response-{workItemId:N}",
            FixedUtcNow,
            FixedUtcNow,
            FixedUtcNow,
            vehicle,
            motTests,
            failure,
            firstRegisteredOn);
        var derived = VehicleLookupProcessedOutcome.Derive(result);
        await workStore.RecordOutcomeAsync(
            workItemId,
            claimed.LeaseToken!,
            supplied?.Invoke(derived) ?? derived,
            VehicleLookupWorkState.Completed,
            null,
            now,
            CancellationToken.None);
    }

    /// <summary>
    /// Four invented yearly MOT tests ending with <paramref name="latestMileage"/>
    /// on 25 September 2025. Looked up on 22 August 2026, inside the horizon
    /// the history's holdout validated, the answer is an Estimate.
    /// </summary>
    private static MotTestObservation[] FixtureMotHistory(long latestMileage = 121_823, bool clearMot = false) =>
    [
        new(new(2022, 9, 25), "PASSED", null, 85_000, VehicleMileageUnit.Miles),
        new(new(2023, 9, 25), "PASSED", null, 97_000, VehicleMileageUnit.Miles),
        new(new(2024, 9, 25), "PASSED", null, 109_500, VehicleMileageUnit.Miles),
        new(new(2025, 9, 25), "PASSED", clearMot ? null : FixtureMotExpiry, latestMileage, VehicleMileageUnit.Miles)
    ];

    private static async Task<VehicleLookupObservation> LatestObservationAsync(LocalDbTestDatabase database, Guid caseId)
    {
        await using var scope = database.CreateAsyncScope();
        var evidence = await scope.ServiceProvider.GetRequiredService<IVehicleEvidenceQueries>()
            .GetAsync(caseId, CancellationToken.None);
        return Assert.IsType<VehicleLookupObservation>(evidence?.LatestObservation);
    }

    private static Task<LocalDbTestDatabase> CreateDatabaseAsync() =>
        LocalDbTestDatabase.CreateAsync(
            configureServices: services =>
                services.AddSingleton(VehicleLookupAvailability.DevelopmentOfflineReplay));

    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var sequence = Math.Abs(caseId.GetHashCode() % 999) + 1;
        await using var context = await database.CreateContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Gap fill test {organizationId:N}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {FixedUtcNow})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version) VALUES ({principalId}, {organizationId}, {$"G{sequence % 997:D3}"}, {lineageId}, {true}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO IntakeReceipts (Id, SourceFileName, MediaType, SourceLength, SourceHash, SourceChannel, ExternalReceiptToken, ReceivedAtUtc, ProcessedAtUtc, SourceReaderKey, SourceReaderVersion, Version, Decision, DecisionReason, EvidenceJson, FieldsJson, OcrCandidatesJson) VALUES ({receiptId}, {"gap-fill.eml"}, {"message/rfc822"}, {1L}, {1.ToString("X64", CultureInfo.InvariantCulture)}, {"manual_upload"}, {receiptId.ToString("D")}, {FixedUtcNow}, {FixedUtcNow}, {"gap-fill-reader"}, {"1"}, {0L}, {"case_created"}, {"Gap fill fixture"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"}, {"{\"version\":1,\"data\":[]}"})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Cases (Id, PrincipalId, SequenceLineageId, Year, Sequence, Reference, Type, InitialState, CustodyState, OriginIntakeReceiptId, InstructionComplete, ImagesComplete, CreatedAtUtc, Version, ConcurrencyToken) VALUES ({caseId}, {principalId}, {lineageId}, {2026}, {sequence}, {$"GAP{caseId:N}"[..10].ToUpperInvariant()}, {"inspection"}, {"review"}, {"confirmed"}, {receiptId}, {true}, {true}, {FixedUtcNow}, {0L}, {Guid.NewGuid()})");
        await CaseWorkFixture.InsertPrimaryWorksAsync(context);
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseWorkflows (CaseId, State, Version, ConcurrencyToken) VALUES ({caseId}, {CaseLifecycleState.Review.ToString()}, {0L}, {Guid.NewGuid()})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseDataSnapshots (WorkId, OriginIntakeReceiptId, OriginSourceChannel, OriginExternalReceiptToken, OriginSourceHash, OriginReceivedAtUtc, SourceReaderKey, SourceReaderVersion, CompletenessPolicyKey, CompletenessPolicyVersion, CompletenessPolicySatisfied, AcceptedAtUtc) VALUES ({caseId}, {receiptId}, {"manual_upload"}, {"gap-fill-source"}, {new string('1', 64)}, {FixedUtcNow}, {"gap-fill-reader"}, {"1"}, {"gap-fill-completeness"}, {1}, {true}, {FixedUtcNow})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO CaseDataFields (WorkId, FieldName, ValueKind, ValueType, Value, SourceKind, SourceIdentity, SourceLabel, PolicyKey, PolicyVersion) VALUES ({caseId}, {"vehicle_registration"}, {"fact"}, {"text"}, {FixtureRegistration}, {"intake_evidence"}, {"instruction.pdf"}, {"page 1"}, {"extraction"}, {1})");
        return caseId;
    }
}
