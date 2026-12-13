using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Not ready Cases a change of workflow profile left with nothing
/// missing, moved into Review by the Worker.
/// </summary>
public sealed partial class EfCaseWorkflowStore : IRelaxedRequirementStore
{
    private static readonly ActionActor RelaxedRequirementActor = ActionActor.SystemWorker("workflow-configuration");

    /// <summary>The history line's words are its event's own label, printed once.</summary>
    private const string RelaxedRequirementReason = "Workflow configuration updated";

    /// <summary>The pages of candidates one run reads.</summary>
    private const int RelaxedRequirementPagesPerRun = 4;

    async Task<int> IRelaxedRequirementStore.MoveOnAsync(int limit, CancellationToken cancellationToken)
    {
        var moved = 0;
        Guid? after = null;
        for (var page = 0; page < RelaxedRequirementPagesPerRun; page++)
        {
            IReadOnlyList<Guid> candidates;
            await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
            {
                candidates = await RelaxedRequirementCandidatesAsync(
                    context, timeProvider.GetUtcNow(), after, limit, cancellationToken);
            }

            foreach (var caseId in candidates)
            {
                if (await StoreConcurrencyRetry.ExecuteAsync(
                        token => MoveOnRelaxedOnceAsync(caseId, token), cancellationToken))
                {
                    moved++;
                }
            }

            if (candidates.Count < limit)
            {
                break;
            }

            after = candidates[^1];
        }

        return moved;
    }

    /// <summary>
    /// The Not ready Cases that lack nothing their Principal's workflow
    /// profile now asks for (<see cref="CaseReadinessReads.WaitingForNothing"/>).
    /// A Garage authorisation and invoice Audit whose instruction and images
    /// are complete waited for its External estimate and is the garage
    /// reconciliation's; any other is this one's.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> RelaxedRequirementCandidatesAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        Guid? after,
        int limit,
        CancellationToken cancellationToken)
    {
        var afterId = after ?? Guid.Empty;
        var workflows = context.CaseWorkflows.Where(workflow =>
            (after == null || workflow.CaseId.CompareTo(afterId) > 0)
            && !(workflow.Case.Type == CaseTypeCodes.Audit
                && workflow.Case.AuditWorkflow == PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode
                && workflow.Case.InstructionComplete
                && workflow.Case.ImagesComplete));
        return await CaseReadinessReads.WaitingForNothing(context, workflows, nowUtc)
            .OrderBy(caseId => caseId)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// One Case, under its workflow lock and in its own transaction, from the
    /// facts as they stand now. The readiness owner decides.
    /// </summary>
    private async Task<bool> MoveOnRelaxedOnceAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || workflow.EditLeaseExpiresAtUtc > now
            || (CaseGarage.Applies(workflow.Case)
                && workflow.Case.InstructionComplete
                && workflow.Case.ImagesComplete))
        {
            return false;
        }

        var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
        if (!await CaseInstructionCompleteness.MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken))
        {
            return false;
        }

        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        AddEvent(
            context,
            workflow,
            RelaxedRequirementActor,
            $"relaxed-requirement:{beforeVersion}",
            RelaxedRequirementReason,
            Hash($"{IRelaxedRequirementStore.MovedEventType}|{caseId:D}|{beforeVersion}"),
            IRelaxedRequirementStore.MovedEventType,
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            JsonSerializer.Serialize(HistoryValue(workflow)));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
