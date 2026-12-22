using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Case's instruction completeness, read from its own accepted data. A
/// Case is complete only when every required instruction item
/// is answered, so the stored fact is re-checked wherever those items are
/// written: when the last one lands the blocker clears on its own.
/// The check only ever clears it; clearing a field afterwards does not block
/// the Case again (operator, 2 November 2026).
/// </summary>
internal static class CaseInstructionCompleteness
{
    /// <summary>The required instruction items the snapshot's accepted data does not answer.</summary>
    /// <param name="principal">The Principal at acceptance. A registration-referenced one-off needs no claim reference.</param>
    internal static IReadOnlyList<string> Missing(CaseDataSnapshotEntity snapshot, PrincipalEntity? principal = null) =>
        InstructionDraftCompleteness.MissingCaseFieldNames(
            CaseDataFieldWriter.ReadEditable(snapshot),
            (principal ?? snapshot.Work.Case.Principal).ReferenceScheme == PrincipalReferenceSchemes.Registration);

    /// <summary>
    /// A system fill can supply the last item the Case waits for, or the last
    /// its instruction lacks in any state. Read the tracked fields, including
    /// those added in this transaction. An Audit has its own data.
    /// </summary>
    internal static async Task RecheckAfterFillAsync(
        PegasusDbContext db,
        CaseWorkflowEntity workflow,
        Guid workId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (workId != workflow.CaseId)
        {
            return;
        }

        var snapshot = await EfCaseDataStore.SnapshotQuery(db, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        if (snapshot is not null)
        {
            await ApplyReadinessAsync(db, workflow, snapshot, nowUtc, cancellationToken);
        }
    }

    /// <summary>
    /// Marks the Case's instruction complete once its data answers every
    /// required item. Returns whether the stored fact changed.
    /// </summary>
    internal static bool CompleteIfPresent(CaseDataSnapshotEntity snapshot) =>
        CompleteIfPresent(snapshot, snapshot.Work.Case, snapshot.Work.Case.Principal);

    /// <summary>The same for a Case being created, whose data is not yet attached to its work.</summary>
    internal static bool CompleteIfPresent(
        CaseDataSnapshotEntity snapshot, CaseEntity caseEntity, PrincipalEntity principal)
    {
        if (caseEntity.InstructionComplete || Missing(snapshot, principal).Count > 0)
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
    /// The same decision (<see cref="ApplyReadinessAsync"/>) for a write that
    /// holds only the Case's workflow. Returns whether the Case entered Review.
    /// </summary>
    internal static async Task<bool> MoveOnFromNotReadyAsync(
        PegasusDbContext db,
        CaseWorkflowEntity workflow,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (workflow.State != nameof(CaseLifecycleState.NotReady) || workflow.AssignedEngineerId is not null)
        {
            return false;
        }

        var snapshot = await EfCaseDataStore.SnapshotQuery(db, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workflow.CaseId, cancellationToken);
        if (snapshot is null)
        {
            return false;
        }

        await ApplyReadinessAsync(db, workflow, snapshot, nowUtc, cancellationToken);
        return workflow.State == nameof(CaseLifecycleState.Review);
    }

    /// <summary>
    /// Takes a Case in Review whose document storage failed back to Not ready
    /// to wait for it, chased, as if it had not been past Not ready. One with
    /// an Engineer stays where it is, and so does a Case in any other stage.
    /// The caller holds the workflow lock and owns the Case version and the
    /// history line.
    /// </summary>
    internal static async Task ReturnUnstoredFromReviewAsync(
        PegasusDbContext db,
        CaseWorkflowEntity workflow,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (workflow.State != nameof(CaseLifecycleState.Review) || workflow.AssignedEngineerId is not null)
        {
            return;
        }

        await db.Entry(workflow).Reference(item => item.Case).LoadAsync(cancellationToken);
        if (workflow.Case.CustodyState != CaseReadinessReads.CustodyFailed)
        {
            return;
        }

        workflow.State = nameof(CaseLifecycleState.NotReady);
        workflow.StateEnteredAtUtc = nowUtc;
        if (await db.CaseDataSnapshots.SingleOrDefaultAsync(item => item.WorkId == workflow.CaseId, cancellationToken)
            is { } snapshot)
        {
            snapshot.CompletenessPolicySatisfied = false;
        }

        await db.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
        await CaseDueWorkScheduler.ScheduleAsync(
            db, workflow, workflow.Case.AcceptedInspectionDeadline, nowUtc, cancellationToken);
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
