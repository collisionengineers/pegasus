using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

using static Pegasus.IntegrationTests.CaseDataCompletenessPersistenceTests;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The two readers of a Case's readiness facts: one statement for a query,
/// and a store's own tracked rows. Every step here reads both and the filter
/// a query uses, so none can say something the others do not.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CaseReadinessFactsPersistenceTests
{
    [Fact]
    public async Task BothReadersAndTheFilterAgreeAsTheCasesDataChanges()
    {
        await using var harness = await CaseDataHarness.CreateAsync();
        // The fixture's instruction states no make, model or incident date.
        Assert.Empty(await MissingAsync(harness));

        await ChangeAsync(harness, (_, snapshot) => snapshot.Work.Case.InstructionComplete = false);
        Assert.Equal(
            [CaseReadinessItemKey.VehicleMake, CaseReadinessItemKey.VehicleModel, CaseReadinessItemKey.IncidentDate],
            await MissingAsync(harness));

        // A suggestion answers nothing; a confirmed value does.
        await ChangeAsync(harness, (_, snapshot) =>
        {
            Set(snapshot, CaseDataFieldNames.VehicleMake, CaseDataCodes.Suggestion, "Ford");
            Set(snapshot, CaseDataFieldNames.VehicleModel, CaseDataCodes.Confirmed, "Focus");
        });
        Assert.Equal(
            [CaseReadinessItemKey.VehicleMake, CaseReadinessItemKey.IncidentDate], await MissingAsync(harness));

        // Nor does an answer of nothing but white space.
        foreach (var blank in new[] { " ", "\t", "\r\n" })
        {
            await ChangeAsync(harness, (_, snapshot) =>
                Set(snapshot, CaseDataFieldNames.VehicleModel, CaseDataCodes.Confirmed, blank));
            Assert.Contains(CaseReadinessItemKey.VehicleModel, await MissingAsync(harness));
        }

        await ChangeAsync(harness, (_, snapshot) =>
            Set(snapshot, CaseDataFieldNames.VehicleModel, CaseDataCodes.Confirmed, "Focus"));

        // A box staff emptied hides the fact behind it.
        await ChangeAsync(harness, (_, snapshot) =>
        {
            Set(snapshot, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Fact, "AB12CDE");
            Set(snapshot, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Confirmed, string.Empty);
            Set(snapshot, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Confirmed, string.Empty);
            snapshot.Work.Case.ImagesComplete = false;
        });
        Assert.Equal(
            [
                CaseReadinessItemKey.ClaimNumber, CaseReadinessItemKey.VehicleRegistration,
                CaseReadinessItemKey.VehicleMake, CaseReadinessItemKey.IncidentDate, CaseReadinessItemKey.Images
            ],
            await MissingAsync(harness));

        // A registration-referenced Principal's Case has no claim number.
        await ChangeAsync(harness, (_, snapshot) =>
            snapshot.Work.Case.Principal.ReferenceScheme = PrincipalReferenceSchemes.Registration);
        Assert.DoesNotContain(CaseReadinessItemKey.ClaimNumber, await MissingAsync(harness));

        // Once the instruction has been complete, only the registration and the mileage are asked for again.
        await ChangeAsync(harness, (_, snapshot) =>
        {
            snapshot.Work.Case.InstructionComplete = true;
            snapshot.Work.Case.CustodyState = "failed";
        });
        Assert.Equal(
            [
                CaseReadinessItemKey.DocumentStorage, CaseReadinessItemKey.VehicleRegistration,
                CaseReadinessItemKey.Images
            ],
            await MissingAsync(harness));
    }

    [Fact]
    public async Task BothReadersAndTheFilterAgreeOnAnAuditsFiledDocuments()
    {
        await using var harness = await CaseDataHarness.CreateAsync();
        await ChangeAsync(harness, (workflow, snapshot) =>
        {
            workflow.State = nameof(CaseLifecycleState.NotReady);
            snapshot.Work.Case.Type = CaseTypeCodes.Audit;
        });
        Assert.Equal([CaseReadinessItemKey.OriginalReport], await MissingAsync(harness));

        // Filed is enough for the original report, stored or not.
        await FileAsync(harness, DocumentSemanticRole.AuditReport, DocumentCustodyStatus.Pending);
        Assert.Empty(await MissingAsync(harness));

        await ChangeAsync(harness, (_, snapshot) =>
            snapshot.Work.Case.AuditWorkflow = PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        Assert.Equal([CaseReadinessItemKey.ExternalEstimate], await MissingAsync(harness));

        // The External estimate counts once it is stored.
        await FileAsync(harness, DocumentSemanticRole.ExternalEstimate, DocumentCustodyStatus.Pending);
        Assert.Equal([CaseReadinessItemKey.ExternalEstimate], await MissingAsync(harness));
        await ChangeAsync(harness, (workflow, _) => workflow.State = nameof(CaseLifecycleState.ReportPreparation));
        Assert.Empty(await MissingAsync(harness));
        await ChangeAsync(harness, (workflow, _) => workflow.State = nameof(CaseLifecycleState.NotReady));
        await FileAsync(harness, DocumentSemanticRole.ExternalEstimate, DocumentCustodyStatus.Confirmed);
        Assert.Empty(await MissingAsync(harness));
    }

    [Fact]
    public async Task BothReadersReadEachSwitchOfTheProfileThePrincipalUsesNow()
    {
        await using var harness = await CaseDataHarness.CreateAsync();
        await ChangeAsync(harness, (_, snapshot) =>
        {
            snapshot.Work.Case.InstructionComplete = false;
            snapshot.Work.Case.ImagesComplete = false;
            foreach (var name in snapshot.Fields.Select(field => field.FieldName).Distinct().ToArray())
            {
                Set(snapshot, name, CaseDataCodes.Confirmed, string.Empty);
            }
        });
        Assert.Equal(Switches.Select(item => item.Key), await MissingAsync(harness));

        var profileId = Guid.NewGuid();
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            context.WorkflowProfiles.Add(new() { Id = profileId, Name = "One switch", Version = 4 });
            await context.SaveChangesAsync();
        }
        await ChangeAsync(harness, (_, snapshot) => snapshot.Work.Case.Principal.WorkflowProfileId = profileId);
        Assert.Empty(await MissingAsync(harness));

        foreach (var (key, turn) in Switches)
        {
            await TurnAsync(harness, profileId, turn, on: true);
            Assert.Equal([key], await MissingAsync(harness));
            await TurnAsync(harness, profileId, turn, on: false);
        }

        await using var read = await harness.Factory.CreateDbContextAsync();
        var facts = await CaseReadinessReads.Facts(read, Workflow(read, harness)).SingleAsync();
        Assert.Equal((profileId, 4), (facts.ProfileId, facts.ProfileVersion));
    }

    [Fact]
    public async Task AStoreSeesWhatItHasNotSavedYet()
    {
        await using var harness = await CaseDataHarness.CreateAsync();
        await using var context = await harness.Factory.CreateDbContextAsync();
        var snapshot = await SnapshotAsync(context, harness);
        Set(snapshot, CaseDataFieldNames.VehicleMileage, CaseDataCodes.Confirmed, string.Empty);

        var written = await CaseReadinessReads.FactsAsync(
            context, snapshot.Work.Case, snapshot, CaseLifecycleState.NotReady, default);
        var stored = await CaseReadinessReads.Facts(context, Workflow(context, harness)).SingleAsync();

        Assert.False(written.VehicleMileageRecorded);
        Assert.True(stored.VehicleMileageRecorded);
    }

    private static readonly (CaseReadinessItemKey Key, Action<WorkflowProfileEntity, bool> Turn)[] Switches =
    [
        (CaseReadinessItemKey.ClaimantName, (profile, on) => profile.RequireClaimantName = on),
        (CaseReadinessItemKey.ClaimNumber, (profile, on) => profile.RequireClaimNumber = on),
        (CaseReadinessItemKey.VehicleRegistration, (profile, on) => profile.RequireVehicleRegistration = on),
        (CaseReadinessItemKey.VehicleMake, (profile, on) => profile.RequireVehicleMake = on),
        (CaseReadinessItemKey.VehicleModel, (profile, on) => profile.RequireVehicleModel = on),
        (CaseReadinessItemKey.VehicleMileage, (profile, on) => profile.RequireVehicleMileage = on),
        (CaseReadinessItemKey.IncidentDate, (profile, on) => profile.RequireIncidentDate = on),
        (CaseReadinessItemKey.InspectionAddress, (profile, on) => profile.RequireInspectionAddress = on),
        (CaseReadinessItemKey.Images, (profile, on) => profile.RequireImages = on)
    ];

    /// <summary>What the stored Case is missing, once the two readers and the filter have agreed on it.</summary>
    private static async Task<IEnumerable<CaseReadinessItemKey>> MissingAsync(CaseDataHarness harness)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var queried = await CaseReadinessReads.Facts(context, Workflow(context, harness)).SingleAsync();
        var state = await Workflow(context, harness).Select(workflow => workflow.State).SingleAsync();
        var snapshot = await SnapshotAsync(context, harness);
        var tracked = await CaseReadinessReads.FactsAsync(
            context, snapshot.Work.Case, snapshot, Enum.Parse<CaseLifecycleState>(state), default);
        Assert.Equal(queried, tracked);

        var evaluation = CaseReadiness.Evaluate(queried);
        var passesTheFilter = await CaseReadinessReads.Facts(context, Workflow(context, harness))
            .Where(CaseReadiness.NothingHolds)
            .Select(facts => facts.CaseId)
            .AnyAsync();
        Assert.Equal(evaluation.NothingHolds, passesTheFilter);
        return evaluation.Missing.Select(item => item.Key);
    }

    private static IQueryable<CaseWorkflowEntity> Workflow(PegasusDbContext context, CaseDataHarness harness) =>
        context.CaseWorkflows.Where(workflow => workflow.CaseId == harness.CaseId);

    private static Task<CaseDataSnapshotEntity> SnapshotAsync(PegasusDbContext context, CaseDataHarness harness) =>
        EfCaseDataStore.SnapshotQuery(context, tracking: true).SingleAsync(item => item.WorkId == harness.CaseId);

    private static async Task ChangeAsync(
        CaseDataHarness harness, Action<CaseWorkflowEntity, CaseDataSnapshotEntity> change)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        change(await Workflow(context, harness).SingleAsync(), await SnapshotAsync(context, harness));
        await context.SaveChangesAsync();
    }

    private static async Task TurnAsync(
        CaseDataHarness harness, Guid profileId, Action<WorkflowProfileEntity, bool> turn, bool on)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        turn(await context.WorkflowProfiles.SingleAsync(item => item.Id == profileId), on);
        await context.SaveChangesAsync();
    }

    private static void Set(CaseDataSnapshotEntity snapshot, string fieldName, string valueKind, string value)
    {
        if (snapshot.Fields.SingleOrDefault(
            field => field.FieldName == fieldName && field.ValueKind == valueKind) is { } row)
        {
            row.Value = value;
            return;
        }

        var confirmed = valueKind == CaseDataCodes.Confirmed;
        snapshot.Fields.Add(new()
        {
            WorkId = snapshot.WorkId,
            FieldName = fieldName,
            ValueKind = valueKind,
            ValueType = CaseDataCodes.Text,
            Value = value,
            SourceKind = confirmed ? CaseDataCodes.StaffCorrection : CaseDataCodes.IntakeEvidence,
            SourceIdentity = "readiness-facts",
            SourceLabel = "Readiness facts",
            PolicyKey = "readiness-facts",
            PolicyVersion = 1,
            ConfirmedByActor = confirmed ? "readiness-facts" : null,
            ConfirmedAtUtc = confirmed ? snapshot.AcceptedAtUtc : null
        });
    }

    private static async Task FileAsync(
        CaseDataHarness harness, DocumentSemanticRole role, DocumentCustodyStatus custody)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var filedAtUtc = harness.TimeProvider.GetUtcNow();
        var ordinal = 100 + await context.Set<DocumentOccurrenceEntity>()
            .CountAsync(occurrence => occurrence.CaseId == harness.CaseId);
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var identity = documentId.ToString("N");
        context.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId, CaseId = harness.CaseId, Ordinal = ordinal, SourceOccurrenceIdentity = identity
            },
            new DocumentVersionEntity
            {
                Id = versionId, DocumentId = documentId, Version = 1, FileName = "filed.pdf",
                MediaType = "application/pdf", ContentLength = 3, Sha256 = new string('b', 64),
                CustodyStatus = custody, CreatedAtUtc = filedAtUtc, CreatedBy = "readiness-facts", IsCurrent = true
            },
            new DocumentOccurrenceEntity
            {
                Id = Guid.NewGuid(), CaseId = harness.CaseId, DocumentId = documentId, VersionId = versionId,
                Ordinal = ordinal, SemanticRole = role, Source = DocumentSource.StaffUpload,
                SourceOccurrenceIdentity = identity, RecordedAtUtc = filedAtUtc, OperationKey = identity
            });
        await context.SaveChangesAsync();
    }
}
