using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A standalone Audit is created with its Original report cells filled from
/// its retained original report, in the acceptance transaction (v28 P51,
/// #840): the report's own reading where it can be read, the intake verdict
/// for Repairable status where the report printed none, and neither where the
/// two disagree.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class OriginalReportPrefillAcceptanceTests
{
    // The hash AllocationTestData gives the synthetic original report asset.
    private static readonly string SeededReportHash = new('c', 64);

    [Fact]
    public async Task AnUnreadableReportLeavesTheIntakeVerdictAloneToFillRepairableStatus()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        // The composed reader finds no retained bytes behind the synthetic asset.
        var cells = await AllocateAsync(factory, receipt.Id, reader: null);

        var outcome = Assert.Single(cells);
        Assert.Equal(AssessmentVocabulary.OriginalReportOutcome, outcome.FieldPath);
        Assert.Equal("repairable", outcome.Value);
        Assert.Equal(nameof(ActorKind.Automation), outcome.RecordedByKind);
        Assert.Equal(OriginalReportPrefillPolicy.RecorderId, outcome.RecordedBy);
    }

    [Fact]
    public async Task TheReportsReadingFillsItsCellsAndADisagreeingOutcomeIsLeftBlank()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        // The seeded evidence's verdict is Repairable; the report says total loss.
        var cells = await AllocateAsync(
            factory,
            receipt.Id,
            new FixedReader(new(SeededReportHash, "Montgomery Assessors", "2026-08-14", "unroadworthy", "total_loss", false)));

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["original_report.assessor"] = "Montgomery Assessors",
                ["original_report.report_date"] = "2026-08-14",
                ["original_report.roadworthiness"] = "unroadworthy"
            },
            cells.ToDictionary(item => item.FieldPath, item => item.Value));
        Assert.All(cells, cell => Assert.Equal(OriginalReportPrefillPolicy.RecorderId, cell.RecordedBy));
    }

    [Fact]
    public async Task AReadingOfOtherBytesIsIgnored()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var cells = await AllocateAsync(
            factory,
            receipt.Id,
            new FixedReader(new(new string('d', 64), "Montgomery Assessors", "2026-08-14", "unroadworthy", null, false)));

        Assert.Equal(AssessmentVocabulary.OriginalReportOutcome, Assert.Single(cells).FieldPath);
    }

    /// <summary>
    /// The mileage the report states fills the Audit's empty mileage before
    /// its gate is read, so an Audit missing nothing else is created in
    /// Review, sourced to the report.
    /// </summary>
    [Fact]
    public async Task AReportStatingAMileageCreatesTheAuditInReviewWithThatMileage()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE Principals SET InspectionMode = N'{PrincipalInspectionModePolicy.ImageBasedAssessmentCode}' WHERE Code = N'PREFILL'");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Audit, "PREFILL", includeVehicleAndIncident: true);
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", "2026-03-09", null, null, false, 28136, "miles"));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.State).SingleAsync());
        var fields = await context.CaseDataFields
            .Where(item => item.WorkId == caseId
                && (item.FieldName == CaseDataFieldNames.VehicleMileage
                    || item.FieldName == CaseDataFieldNames.VehicleMileageUnit))
            .ToDictionaryAsync(item => item.FieldName);
        var reportAssetId = await context.Set<StandaloneAuditEvidenceEntity>()
            .Where(item => item.Id == evidenceId)
            .Select(item => item.OriginalReportAssetId)
            .SingleAsync();
        var mileage = fields[CaseDataFieldNames.VehicleMileage];
        Assert.Equal("28136", mileage.Value);
        Assert.Equal(CaseDataCodes.Fact, mileage.ValueKind);
        Assert.Equal(CaseDataCodes.IntakeEvidence, mileage.SourceKind);
        Assert.Equal(reportAssetId.ToString("D"), mileage.SourceIdentity);
        Assert.Equal("Bodyshopreport-V1.pdf", mileage.SourceLabel);
        Assert.Equal(OriginalReportPrefillPolicy.MileagePolicyKey, mileage.PolicyKey);
        Assert.Equal("miles", fields[CaseDataFieldNames.VehicleMileageUnit].Value);
    }

    [Fact]
    public async Task AReportStatingAMileageWithTheFullReaderVersionCreatesTheAuditAndPersistsItsCandidate()
    {
        Assert.True(MimeKitPdfPigOpenXmlIntakeSourceReader.ReaderVersion.Length > WorkMileageModelConfiguration.OccurrenceMaxLength);
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE Principals SET InspectionMode = N'{PrincipalInspectionModePolicy.ImageBasedAssessmentCode}' WHERE Code = N'PREFILL'");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Audit, "PREFILL", includeVehicleAndIncident: true);
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(
                SeededReportHash,
                "Connexus Vehicle Assessors",
                "2026-03-09",
                null,
                null,
                false,
                28136,
                "miles",
                MileageReaderVersion: MimeKitPdfPigOpenXmlIntakeSourceReader.ReaderVersion,
                MileageRawText: "Speedo: 28136 Miles"));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.State).SingleAsync());
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(28136L, candidate.Value);
        Assert.Equal(OriginalReportPrefillPolicy.MileagePolicyKey, candidate.PolicyKey);
        Assert.InRange(candidate.Occurrence.Length, 1, WorkMileageModelConfiguration.OccurrenceMaxLength);
    }

    [Fact]
    public async Task AnEstimatedReportFigureIsRetainedButDoesNotFillTheCase()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);
        var caseId = await AcceptCompleteAuditAsync(factory, receipt, evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", "2026-03-09", null, null, false,
                MileageRawText: "Odometer 115,977 ESTIMATED", CandidateMileage: 115977,
                CandidateMileageUnit: "miles", MileageNotReading: true));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await context.CaseDataFields.AnyAsync(item => item.WorkId == caseId
            && item.FieldName == CaseDataFieldNames.VehicleMileage));
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(115977L, candidate.Value);
        Assert.Equal("Estimated", candidate.Qualifier);
        var decision = await context.WorkMileageDecisions.SingleAsync(item => item.CandidateId == candidate.Id);
        Assert.Equal("Held", decision.Decision);
    }

    [Fact]
    public async Task AReportForADifferentRegistrationIsRetainedButDoesNotFillMileage()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);
        var caseId = await AcceptCompleteAuditAsync(
            factory, receipt, evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", "2026-03-09", null, null, false, 28136, "miles", "ZZ00ZZZ"));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await context.CaseDataFields.AnyAsync(item => item.WorkId == caseId
            && item.FieldName == CaseDataFieldNames.VehicleMileage));
        var candidate = await context.WorkMileageCandidates.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal("ZZ00ZZZ", candidate.Registration);
        Assert.Equal(28136L, candidate.Value);
        var decision = await context.WorkMileageDecisions.SingleAsync(item => item.CandidateId == candidate.Id);
        Assert.Equal("Held", decision.Decision);
    }

    [Fact]
    public async Task AReportStatingNoMileageLeavesTheAuditNotReady()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", "2026-03-09", null, null, false));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(
            nameof(CaseLifecycleState.NotReady),
            await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.State).SingleAsync());
        Assert.False(await context.CaseDataFields.AnyAsync(item =>
            item.WorkId == caseId && item.FieldName == CaseDataFieldNames.VehicleMileage));
    }

    /// <summary>
    /// A standalone Audit's Inspection date is its original report's date and
    /// never the Received date: with none read, nothing is put in its place.
    /// </summary>
    [Theory]
    [InlineData("2026-03-09")]
    [InlineData(null)]
    public async Task AStandaloneAuditTakesItsOriginalReportsDateAsItsInspectionDate(string? reportDate)
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", reportDate, null, null, false));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var dates = await context.CaseDataFields
            .Where(item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.InspectionDate)
            .ToListAsync();
        Assert.DoesNotContain(dates, item => item.PolicyKey == CaseDataPolicy.ReceivedInspectionDatePolicyKey);
        if (reportDate is not null)
        {
            var date = Assert.Single(dates);
            Assert.Equal(reportDate, date.Value);
            Assert.Equal(CaseDataCodes.IntakeEvidence, date.SourceKind);
            Assert.Equal(OriginalReportPrefillPolicy.InspectionDatePolicyKey, date.PolicyKey);
        }
    }

    /// <summary>
    /// An Audit that follows Garage authorisation and invoice is created with
    /// its report's four details, but the report gives it neither a mileage
    /// nor an Inspection date, as marking one does not.
    /// </summary>
    [Fact]
    public async Task AGarageAuditTakesNoMileageOrInspectionDateFromItsOriginalReport()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        await using (var principals = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            (await principals.Principals.SingleAsync(item => item.Code == "PREFILL")).AuditWorkflow =
                PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode;
            await principals.SaveChangesAsync();
        }
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(SeededReportHash, "Connexus Vehicle Assessors", "2026-03-09", "roadworthy", null, false, 28136, "miles"));

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Equal(
            PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode,
            await context.Cases.Where(item => item.Id == caseId).Select(item => item.AuditWorkflow).SingleAsync());
        Assert.False(await context.CaseDataFields.AnyAsync(item => item.WorkId == caseId
            && (item.FieldName == CaseDataFieldNames.VehicleMileage
                || item.PolicyKey == OriginalReportPrefillPolicy.InspectionDatePolicyKey)));
        Assert.False(await context.WorkMileageCandidates.AnyAsync(
            item => item.WorkId == caseId && item.PolicyKey == OriginalReportPrefillPolicy.MileagePolicyKey));
        Assert.Equal(
            new Dictionary<string, string>
            {
                [AssessmentVocabulary.OriginalReportAssessor] = "Connexus Vehicle Assessors",
                [AssessmentVocabulary.OriginalReportDate] = "2026-03-09",
                [AssessmentVocabulary.OriginalReportRoadworthiness] = "roadworthy",
                [AssessmentVocabulary.OriginalReportOutcome] = "repairable"
            },
            await context.CaseAssessmentFields
                .Where(item => item.WorkId == caseId && item.FieldPath.StartsWith("original_report."))
                .ToDictionaryAsync(item => item.FieldPath, item => item.Value));
    }

    /// <summary>
    /// An instruction that gives no date has the day received stand in for it
    /// (QDOS); a standalone Audit takes no Inspection date from that.
    /// </summary>
    [Fact]
    public async Task AStandaloneAuditNeverTakesTheDayReceivedThatStandsInForADate()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        var standIn = new DateOnly(2031, 5, 6);
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(
            factory.Services, CaseType.Audit, "PREFILL", defaultedInspectionDate: standIn);
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);

        var caseId = await AcceptCompleteAuditAsync(
            factory,
            receipt,
            evidenceId,
            new(SeededReportHash, "Davies & Gray", null, null, null, false),
            standIn);

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.False(await context.CaseDataFields.AnyAsync(
            item => item.WorkId == caseId && item.FieldName == CaseDataFieldNames.InspectionDate));
    }

    /// <summary>
    /// Correct principal reads the replacement's own original report: what
    /// staff corrected on the original Case stays with that Case.
    /// </summary>
    [Fact]
    public async Task AReplacementReadsItsOwnOriginalReport()
    {
        using var factory = new IntakeWebApplicationFactory();
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "PREFILL");
        await AllocationTestData.SeedPrincipalAsync(factory.Services, "CORRECT");
        var receipt = await AllocationTestData.StoreDefinitiveReceiptAsync(factory.Services, CaseType.Audit, "PREFILL");
        var evidenceId = await AllocationTestData.SeedAutomaticAuditEvidenceAsync(factory.Services, receipt.Id);
        var reading = new OriginalReportReading(
            SeededReportHash, "Montgomery Assessors", "2026-08-14", "unroadworthy", null, false);
        var caseId = await AcceptCompleteAuditAsync(factory, receipt, evidenceId, reading);
        await using (var correction = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            var assessor = await correction.CaseAssessmentFields.SingleAsync(
                item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.OriginalReportAssessor);
            assessor.Value = "Corrected Assessors";
            assessor.RecordedByKind = nameof(ActorKind.Staff);
            assessor.RecordedBy = Guid.NewGuid().ToString("D");
            await correction.SaveChangesAsync();
        }

        Guid replacementId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
            var workflow = await services.GetRequiredService<ICaseWorkflowStore>().GetAsync(caseId, CancellationToken.None);
            var lease = await services.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, workflow!.Version, actor, "claim-replacement"), CancellationToken.None);
            var replaced = await ActivatorUtilities
                .CreateInstance<CreateLinkedReplacement>(services, new FixedReader(reading))
                .ExecuteAsync(
                    new(caseId, workflow.Version, actor, "replace-audit", "Wrong Principal.", lease.Token, "CORRECT"),
                    CancellationToken.None);
            replacementId = replaced.Identity.CaseId;
        }

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var cells = await context.CaseAssessmentFields
            .Where(item => item.FieldPath.StartsWith("original_report."))
            .ToListAsync();
        Assert.Equal(
            new Dictionary<string, string>
            {
                [AssessmentVocabulary.OriginalReportAssessor] = "Montgomery Assessors",
                [AssessmentVocabulary.OriginalReportDate] = "2026-08-14",
                [AssessmentVocabulary.OriginalReportRoadworthiness] = "unroadworthy",
                [AssessmentVocabulary.OriginalReportOutcome] = "repairable"
            },
            cells.Where(item => item.WorkId == replacementId).ToDictionary(item => item.FieldPath, item => item.Value));
        Assert.All(
            cells.Where(item => item.WorkId == replacementId),
            cell => Assert.Equal(OriginalReportPrefillPolicy.RecorderId, cell.RecordedBy));
        Assert.Equal(
            "Corrected Assessors",
            cells.Single(item => item.WorkId == caseId && item.FieldPath == AssessmentVocabulary.OriginalReportAssessor).Value);
    }

    /// <summary>
    /// A standalone Audit accepted with its instruction and images complete,
    /// seeded from <paramref name="reading"/>, so only its mileage decides
    /// whether it is created in Review.
    /// </summary>
    private static async Task<Guid> AcceptCompleteAuditAsync(
        IntakeWebApplicationFactory factory,
        IntakeReceipt receipt,
        Guid evidenceId,
        OriginalReportReading reading,
        DateOnly? deadline = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var acceptance = ActivatorUtilities.CreateInstance<AcceptIntake>(scope.ServiceProvider, new FixedReader(reading));
        var outcome = await acceptance.ExecuteAsync(
            new(
                receipt.Id,
                receipt.Version,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                $"accept-report-mileage:{Guid.NewGuid():N}",
                CaseType.Audit,
                "PREFILL",
                new(true, true),
                StandaloneAuditEvidenceId: evidenceId,
                AcceptedInspectionDeadline: deadline),
            CancellationToken.None);
        return outcome.Identity.CaseId;
    }

    private static async Task<List<CaseAssessmentFieldEntity>> AllocateAsync(
        IntakeWebApplicationFactory factory,
        Guid receiptId,
        IReadOriginalReport? reader)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var acceptance = reader is null
                ? services.GetRequiredService<IAcceptIntake>()
                : ActivatorUtilities.CreateInstance<AcceptIntake>(services, reader);
            var result = await new AllocateIntake(
                    services.GetRequiredService<IIntakeReceiptQueries>(),
                    services.GetRequiredService<IIntakeAllocationStore>(),
                    acceptance,
                    services.GetRequiredService<TimeProvider>(),
                    services.GetRequiredService<IStandaloneAuditEvidenceQueries>())
                .AttemptAutomaticAsync(services, receiptId, Guid.NewGuid());
            Assert.Equal(IntakeAllocationProjectionStatus.Succeeded, result?.State.Status);
        }

        await using var context = await (await factory.DatabaseAsync).CreateContextAsync();
        var caseId = await context.Cases
            .Where(item => item.OriginIntakeReceiptId == receiptId)
            .Select(item => item.Id)
            .SingleAsync();
        // The Original report cells only: the agreed fee the Case took from
        // its Principal, its Good pre-incident condition and the Desktop
        // Assessment switch its Principal's Inspection mode set are not
        // the reading's.
        return await context.CaseAssessmentFields
            .Where(item => item.WorkId == caseId
                && item.FieldPath != AssessmentVocabulary.AgreedFee
                && item.FieldPath != AssessmentVocabulary.VehicleCondition
                && item.FieldPath != AssessmentVocabulary.ReportIncludeDesktopAssessment)
            .ToListAsync();
    }

    private sealed class FixedReader(OriginalReportReading reading) : IReadOriginalReport
    {
        public Task<OriginalReportReading?> ForIntakeAsync(
            Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            Task.FromResult<OriginalReportReading?>(reading);

        public Task<OriginalReportRead> ForDocumentAsync(
            ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRead> ForContentAsync(
            string fileName, string mediaType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
            Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
