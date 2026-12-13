using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Case's instruction completeness, read from its own accepted data. A
/// Case created directly is complete only when every required instruction item
/// is answered, so the stored fact is re-checked wherever those items are
/// written: when the last one lands the blocker clears on its own.
/// The check only ever clears it; clearing a field afterwards does not block
/// the Case again (operator, 2 November 2026).
/// </summary>
internal static class CaseInstructionCompleteness
{
    /// <summary>The required instruction items the snapshot's accepted data does not answer.</summary>
    internal static IReadOnlyList<string> Missing(CaseDataSnapshotEntity snapshot) =>
        InstructionDraftCompleteness.MissingCaseFieldNames(
            CaseDataFieldWriter.ReadEditable(snapshot),
            snapshot.Work.Case.Principal.ReferenceScheme == PrincipalReferenceSchemes.Registration);

    /// <summary>
    /// The claim facts (claimant name, claim number) the snapshot's accepted
    /// data does not answer. A Case created without them starts with its
    /// instruction incomplete, on every route.
    /// </summary>
    /// <param name="principal">The Case's Principal: a registration-referenced one-off is asked no claim number.</param>
    internal static IReadOnlyList<string> MissingClaimFacts(CaseDataSnapshotEntity snapshot, PrincipalEntity principal) =>
        InstructionDraftCompleteness.MissingCaseClaimFieldNames(
            CaseDataFieldWriter.ReadEditable(snapshot),
            principal.ReferenceScheme == PrincipalReferenceSchemes.Registration);

    /// <summary>
    /// The vehicle gate of a Case in <paramref name="state"/>,
    /// or of one being created when it is null, from its accepted data: a
    /// Case with no registration or no mileage stays Not ready; one past Not
    /// ready has passed the gate.
    /// </summary>
    /// <param name="garage">The Case's garage facts (<see cref="CaseGarage"/>).</param>
    internal static CaseVehicleGate VehicleGate(
        CaseDataSnapshotEntity snapshot, CaseLifecycleState? state, CaseGarageFacts garage)
    {
        var data = CaseDataFieldWriter.ReadEditable(snapshot);
        return CaseCompletenessPolicy.VehicleGate(state, data.VehicleRegistration, data.VehicleMileage, garage);
    }

    /// <summary>The vehicle gate of a Case from its stored workflow state.</summary>
    internal static CaseVehicleGate StoredVehicleGate(
        CaseDataSnapshotEntity snapshot, string workflowState, CaseGarageFacts garage) =>
        VehicleGate(snapshot, Enum.Parse<CaseLifecycleState>(workflowState), garage);

    /// <summary>The vehicle gate (<see cref="StoredVehicleGate"/>) read from the Case's stored data.</summary>
    internal static async Task<CaseVehicleGate> StoredVehicleGateAsync(
        PegasusDbContext db, Guid caseId, string workflowState, CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(db, tracking: false)
            .SingleOrDefaultAsync(item => item.WorkId == caseId, cancellationToken)
            ?? throw new InvalidDataException("The Case has no data snapshot.");
        return StoredVehicleGate(
            snapshot, workflowState, await CaseGarage.ReadAsync(db, caseId, cancellationToken));
    }

    /// <summary>
    /// Marks the Case's instruction complete once its data answers every
    /// required item. Returns whether the stored fact changed.
    /// </summary>
    internal static bool CompleteIfPresent(CaseDataSnapshotEntity snapshot)
    {
        var caseEntity = snapshot.Work.Case;
        if (caseEntity.InstructionComplete || Missing(snapshot).Count > 0)
        {
            return false;
        }

        caseEntity.InstructionComplete = true;
        return true;
    }

    /// <summary>
    /// Decides the Case's readiness after a write changed a fact of its own
    /// work, and moves it to Review when it waited at Not ready for nothing
    /// else and has no Engineer, stopping its chase. The caller holds the
    /// workflow lock, owns the Case version and the history line, and has
    /// saved the files it recorded.
    /// </summary>
    /// <param name="staffSave">
    /// The write is a staff save of the Case's data. Only such a save moves a
    /// Case that had been past Not ready and that staff returned to it; a
    /// lookup, a filing, a release from hold and the Worker leave it there.
    /// </param>
    internal static async Task<CaseReadinessEvaluation> ApplyReadinessAsync(
        PegasusDbContext db,
        CaseWorkflowEntity workflow,
        CaseDataSnapshotEntity snapshot,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool staffSave = false)
    {
        CompleteIfPresent(snapshot);
        var readiness = CaseReadiness.Evaluate(await CaseReadinessReads.FactsAsync(
            db,
            snapshot.Work.Case,
            snapshot,
            Enum.Parse<CaseLifecycleState>(workflow.State),
            cancellationToken));
        if (workflow.State == nameof(CaseLifecycleState.NotReady)
            && workflow.AssignedEngineerId is null
            && readiness.NothingHolds
            && (staffSave || !snapshot.CompletenessPolicySatisfied))
        {
            // The chase to stop is the Case's stored one.
            await db.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
            workflow.State = nameof(CaseLifecycleState.Review);
            workflow.StateEnteredAtUtc = nowUtc;
            CaseChaseState.Stop(workflow);
            Record(snapshot, readiness, pastNotReady: true);
        }

        return readiness;
    }

    /// <summary>
    /// Records the workflow profile the Case was decided by and whether it has
    /// been past Not ready. It is written where a Case is created and where
    /// one is taken past Not ready, never by a write that leaves it waiting.
    /// </summary>
    internal static void Record(
        CaseDataSnapshotEntity snapshot, CaseReadinessEvaluation readiness, bool pastNotReady)
    {
        snapshot.CompletenessPolicyKey = readiness.PolicyKey;
        snapshot.CompletenessPolicyVersion = readiness.PolicyVersion;
        snapshot.CompletenessPolicySatisfied = pastNotReady;
    }
}
