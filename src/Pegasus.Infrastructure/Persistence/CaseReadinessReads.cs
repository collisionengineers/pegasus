using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The stored facts a Case's readiness is decided from
/// (<see cref="CaseReadiness"/>), with the profile its Principal uses now.
/// There are two readers because a store must see what it has just written
/// and not yet saved: <see cref="Facts"/> is one statement for a query to
/// filter, and <see cref="FactsAsync"/> reads a writer's own tracked rows.
/// Both read the Case's own work, never a further Audit's, and neither keeps
/// anything between reads.
/// </summary>
internal static class CaseReadinessReads
{
    internal const string CustodyFailed = "failed";

    /// <summary>A stored answer says something: it holds a character that is no space, tab or line break.</summary>
    private const string SaysSomething = "%[^ \t\r\n]%";

    /// <summary>
    /// The facts of the Cases <paramref name="workflows"/> selects. A query
    /// narrows them with <see cref="CaseReadiness.NothingHolds"/>, or names
    /// what is missing with <see cref="CaseReadiness.Evaluate"/>.
    /// </summary>
    internal static IQueryable<CaseReadinessFacts> Facts(
        PegasusDbContext db, IQueryable<CaseWorkflowEntity> workflows)
    {
        // The rows that answer a field: the one staff confirmed, else the
        // intake fact. A confirmed blank is a box staff emptied, so it
        // answers nothing and hides the fact behind it.
        var answers = db.CaseDataFields.Where(row => EF.Functions.Like(row.Value, SaysSomething)
            && (row.ValueKind == CaseDataCodes.Confirmed
                || (row.ValueKind == CaseDataCodes.Fact
                    && !db.CaseDataFields.Any(confirmed => confirmed.WorkId == row.WorkId
                        && confirmed.FieldName == row.FieldName
                        && confirmed.ValueKind == CaseDataCodes.Confirmed))));
        var estimates = CaseGarage.Confirmed(db, DocumentSemanticRole.ExternalEstimate);
        var originalReports = EfDocumentCustodyStore.CurrentAuditReports(db);
        var notReady = nameof(CaseLifecycleState.NotReady);
        return workflows.AsNoTracking().Select(workflow => new CaseReadinessFacts
        {
            CaseId = workflow.CaseId,
            OnTheWayIn = workflow.State == notReady,
            StorageFailed = workflow.Case.CustodyState == CustodyFailed,
            OriginalReportMissing = workflow.Case.Type == CaseTypeCodes.Audit
                && workflow.Case.AuditWorkflow == PrincipalAuditWorkflowPolicy.OriginalEngineerReportCode
                && workflow.Case.StandaloneAuditEvidenceId == null
                && !originalReports.Any(report => report.CaseId == workflow.CaseId),
            InstructionComplete = workflow.Case.InstructionComplete,
            HasClaimNumberToGive =
                workflow.Case.Principal.ReferenceScheme != PrincipalReferenceSchemes.Registration,
            ClaimantNameRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.ClaimantName),
            ClaimNumberRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.ClaimNumber),
            VehicleRegistrationRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.VehicleRegistration),
            VehicleMakeRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.VehicleMake),
            VehicleModelRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.VehicleModel),
            VehicleMileageRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.VehicleMileage),
            IncidentDateRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.IncidentDate),
            InspectionAddressRecorded = answers.Any(row => row.WorkId == workflow.CaseId
                && row.FieldName == CaseDataFieldNames.InspectionAddress),
            ImagesComplete = workflow.Case.ImagesComplete,
            ExternalEstimateAwaited = workflow.Case.Type == CaseTypeCodes.Audit
                && workflow.Case.AuditReference == null
                && workflow.Case.AuditWorkflow == PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode
                && !estimates.Any(estimate => estimate.CaseId == workflow.CaseId),
            ProfileId = workflow.Case.Principal.WorkflowProfile.Id,
            ProfileVersion = workflow.Case.Principal.WorkflowProfile.Version,
            Requires = new()
            {
                ClaimantName = workflow.Case.Principal.WorkflowProfile.RequireClaimantName,
                ClaimNumber = workflow.Case.Principal.WorkflowProfile.RequireClaimNumber,
                VehicleRegistration = workflow.Case.Principal.WorkflowProfile.RequireVehicleRegistration,
                VehicleMake = workflow.Case.Principal.WorkflowProfile.RequireVehicleMake,
                VehicleModel = workflow.Case.Principal.WorkflowProfile.RequireVehicleModel,
                VehicleMileage = workflow.Case.Principal.WorkflowProfile.RequireVehicleMileage,
                IncidentDate = workflow.Case.Principal.WorkflowProfile.RequireIncidentDate,
                InspectionAddress = workflow.Case.Principal.WorkflowProfile.RequireInspectionAddress,
                Images = workflow.Case.Principal.WorkflowProfile.RequireImages
            }
        });
    }

    /// <summary>
    /// Those of <paramref name="workflows"/> the Worker may take out of Not
    /// ready: no Engineer, not archived, nobody editing, nothing holding the
    /// Case, and never past Not ready before, so one staff returned stays.
    /// The decision is asked again under the Case's lock.
    /// </summary>
    internal static IQueryable<Guid> WaitingForNothing(
        PegasusDbContext db, IQueryable<CaseWorkflowEntity> workflows, DateTimeOffset nowUtc) =>
        Waiting(db, workflows, nowUtc, CaseReadiness.NothingHolds);

    /// <summary>
    /// Those that waited for their External estimate: the Garage authorisation
    /// and invoice Audits that have it and lack nothing any profile can ask
    /// for. The garage reconciliation moves these. One that lacks an item its
    /// profile does not ask for is moved by the profile's reconciliation, as
    /// any other Case is.
    /// </summary>
    internal static IQueryable<Guid> WaitedForTheirEstimate(PegasusDbContext db, DateTimeOffset nowUtc) =>
        Waiting(
            db,
            db.CaseWorkflows.Where(workflow => workflow.Case.Type == CaseTypeCodes.Audit
                && workflow.Case.AuditReference == null
                && workflow.Case.AuditWorkflow == PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode),
            nowUtc,
            CaseReadiness.NothingHoldsUnderAnyProfile);

    private static IQueryable<Guid> Waiting(
        PegasusDbContext db,
        IQueryable<CaseWorkflowEntity> workflows,
        DateTimeOffset nowUtc,
        Expression<Func<CaseReadinessFacts, bool>> decision)
    {
        var notReady = nameof(CaseLifecycleState.NotReady);
        return Facts(db, workflows.Where(workflow => workflow.State == notReady
                && workflow.AssignedEngineerId == null
                && workflow.ArchivedAtUtc == null
                && (workflow.EditLeaseExpiresAtUtc == null || workflow.EditLeaseExpiresAtUtc <= nowUtc)
                && db.CaseDataSnapshots.Any(snapshot =>
                    snapshot.WorkId == workflow.CaseId && !snapshot.CompletenessPolicySatisfied)))
            .Where(decision)
            .Select(facts => facts.CaseId);
    }

    /// <summary>
    /// The facts of the Case a store is writing, its unsaved changes to the
    /// Case and its data included. The profile and the filed documents are
    /// read from the database in the caller's transaction, so a store saves
    /// the files it records before it asks.
    /// </summary>
    /// <param name="snapshot">The data of the Case's own work.</param>
    /// <param name="state">The Case's state, or null for a Case being created.</param>
    internal static async Task<CaseReadinessFacts> FactsAsync(
        PegasusDbContext db,
        CaseEntity caseEntity,
        CaseDataSnapshotEntity snapshot,
        CaseLifecycleState? state,
        CancellationToken cancellationToken)
    {
        if (snapshot.WorkId != caseEntity.Id)
        {
            throw new InvalidOperationException("Readiness is decided from the Case's own work.");
        }

        var principal = await db.Principals.AsNoTracking()
            .Where(item => item.Id == caseEntity.PrincipalId)
            .Select(item => new { item.ReferenceScheme, item.WorkflowProfile })
            .SingleAsync(cancellationToken);
        var profile = EfWorkflowProfileStore.Map(principal.WorkflowProfile);
        var caseType = CaseTypeCodes.Parse(caseEntity.Type);
        var auditWorkflow = PrincipalAuditWorkflowPolicy.Parse(caseEntity.AuditWorkflow);
        var originalReportMissing = OriginalReportPolicy.ReadsTheDocuments(
                caseType, auditWorkflow, caseEntity.StandaloneAuditEvidenceId)
            && !await EfDocumentCustodyStore.CurrentAuditReports(db, caseEntity.Id).AnyAsync(cancellationToken);
        var externalEstimateAwaited = CaseGarage.Applies(caseEntity)
            && !await CaseGarage.HasConfirmedAsync(
                db, caseEntity.Id, DocumentSemanticRole.ExternalEstimate, cancellationToken);
        return new()
        {
            CaseId = caseEntity.Id,
            OnTheWayIn = state is null or CaseLifecycleState.NotReady,
            StorageFailed = caseEntity.CustodyState == CustodyFailed,
            OriginalReportMissing = originalReportMissing,
            InstructionComplete = caseEntity.InstructionComplete,
            HasClaimNumberToGive = principal.ReferenceScheme != PrincipalReferenceSchemes.Registration,
            ClaimantNameRecorded = Answered(CaseDataFieldNames.ClaimantName),
            ClaimNumberRecorded = Answered(CaseDataFieldNames.ClaimNumber),
            VehicleRegistrationRecorded = Answered(CaseDataFieldNames.VehicleRegistration),
            VehicleMakeRecorded = Answered(CaseDataFieldNames.VehicleMake),
            VehicleModelRecorded = Answered(CaseDataFieldNames.VehicleModel),
            VehicleMileageRecorded = Answered(CaseDataFieldNames.VehicleMileage),
            IncidentDateRecorded = Answered(CaseDataFieldNames.IncidentDate),
            InspectionAddressRecorded = Answered(CaseDataFieldNames.InspectionAddress),
            ImagesComplete = caseEntity.ImagesComplete,
            ExternalEstimateAwaited = externalEstimateAwaited,
            ProfileId = profile.Id,
            ProfileVersion = profile.Version,
            Requires = profile.Requires
        };

        bool Answered(string fieldName) =>
            !string.IsNullOrWhiteSpace(CaseDataFieldValues.Accepted(snapshot.Fields, fieldName));
    }
}
