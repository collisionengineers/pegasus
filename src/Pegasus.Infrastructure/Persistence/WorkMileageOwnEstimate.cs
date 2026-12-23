using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// A filed estimate whose type moves between ours and an outside firm's after
/// its mileage was read: its figure moves with it on every work of the Case.
/// Typed CE estimate, it becomes our own estimate's and no longer stands over
/// the figure the Case had before it (operator, 17 December 2026: "no, our own
/// estimate should never replace the mileage"). Typed External estimate, it is
/// an outside firm's estimate, whose figure stands on the documents rung as
/// before (the lead's reading of the operator's answer, 17 December 2026).
/// </summary>
internal static class WorkMileageOwnEstimate
{
    /// <summary>
    /// Moves the version's estimate-read candidates to the source, rank and
    /// policy of our own estimate (<paramref name="ours"/>) or of an outside
    /// estimate, gives the Case fields that carry its figure the same policy
    /// (the report sentence follows it), and decides each changed work's
    /// mileage again. A work whose report was sent keeps its mileage and
    /// sentence; only its candidates move. A report the change makes out of
    /// date is marked so.
    /// </summary>
    internal static async Task RetypeAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid versionId,
        bool ours,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var caseId = workflow.CaseId;
        var (fromSource, fromKey) = ours
            ? (MileageCandidateSource.Document, FiledEstimateReading.MileagePolicyKey)
            : (MileageCandidateSource.OwnEstimate, CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey);
        var (toSource, toKey, toVersion) = ours
            ? (MileageCandidateSource.OwnEstimate, CaseVehicleMileageSourcePolicy.OwnEstimatePolicyKey,
                CaseVehicleMileageSourcePolicy.OwnEstimatePolicyVersion)
            : (MileageCandidateSource.Document, FiledEstimateReading.MileagePolicyKey,
                FiledEstimateReading.MileagePolicyVersion);
        var versionKey = versionId.ToString("D");
        var workIds = await context.ActiveCaseWorks.Where(item => item.CaseId == caseId)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        var fromKind = fromSource.ToString();
        var candidates = await context.WorkMileageCandidates
            .Where(item => workIds.Contains(item.WorkId)
                && item.SourceKind == fromKind
                && item.SourceIdentity == versionKey
                && item.PolicyKey == fromKey)
            .ToListAsync(cancellationToken);
        foreach (var candidate in candidates)
        {
            candidate.SourceKind = toSource.ToString();
            candidate.Rank = WorkMileagePolicy.GetRank(toSource);
            candidate.PolicyKey = toKey;
            candidate.PolicyVersion = toVersion;
        }

        var movedIds = candidates.Select(item => item.Id).ToHashSet();
        foreach (var workId in candidates.Select(item => item.WorkId).Distinct())
        {
            if (await WorkMileageSentBoundary.HasSentReportAsync(context, caseId, workId, cancellationToken))
            {
                continue;
            }

            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
            if (snapshot is null)
            {
                continue;
            }

            var before = EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields);
            var awaitsMileage = workId == caseId && workflow.State == nameof(CaseLifecycleState.NotReady)
                && CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage) is null;
            foreach (var field in snapshot.Fields.Where(item =>
                         item.FieldName is CaseDataFieldNames.VehicleMileage or CaseDataFieldNames.VehicleMileageUnit
                         && item.SourceKind == CaseDataCodes.IntakeEvidence
                         && item.SourceIdentity == versionKey
                         && item.PolicyKey == fromKey))
            {
                field.PolicyKey = toKey;
                field.PolicyVersion = toVersion;
            }

            // Typed ours, the figure gives way to the one that stood before it.
            var restore = ours ? await StandingBeforeAsync(context, workId, movedIds, cancellationToken) : null;
            await WorkMileageRejudge.AgainstStoredHistoryAsync(context, snapshot, now, cancellationToken, restore);
            // Correcting one of two conflicting readings can leave a single usable mileage.
            if (awaitsMileage && CaseDataFieldValues.AcceptedField(snapshot.Fields, CaseDataFieldNames.VehicleMileage) is not null)
            {
                CaseInstructionCompleteness.CompleteIfPresent(snapshot);
                await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, now, cancellationToken);
            }
            var freshness = CaseReportFreshness.ClassifyVehicle(
                before, EfVehicleLookupWorkStore.ReportVehicleDependencies(snapshot.Fields));
            if (freshness.IsStale)
            {
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                    context, caseId, workId, freshness.ReasonCode!, now, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The kept figure that stood on the work just before a moved figure that
    /// stands now, by the ledger's own Standing decisions, when it can still
    /// stand; none when no moved figure stands or none stood before it.
    /// </summary>
    private static async Task<Guid?> StandingBeforeAsync(
        PegasusDbContext context, Guid workId, HashSet<Guid> movedIds, CancellationToken cancellationToken)
    {
        var ledger = await WorkMileageLedger.LoadAsync(context, workId, cancellationToken);
        var standingSince = ledger.Candidates
            .Where(item => movedIds.Contains(item.Id))
            .Select(item => ledger.Latest(item.Id))
            .Where(latest => latest?.Decision == "Standing")
            .Select(latest => (DateTimeOffset?)latest!.DecidedAtUtc)
            .Max();
        if (standingSince is not { } since)
        {
            return null;
        }

        return ledger.Candidates
            .Where(item => !movedIds.Contains(item.Id)
                && ledger.Latest(item.Id) is { } latest && WorkMileageWriter.EligibleForSelection(latest))
            .Select(item => (item.Id, Stood: ledger.Decisions
                .Where(decision => decision.CandidateId == item.Id && decision.Decision == "Standing"
                    && decision.DecidedAtUtc <= since)
                .OrderByDescending(decision => decision.DecidedAtUtc)
                .ThenByDescending(decision => decision.Sequence)
                .FirstOrDefault()))
            .Where(item => item.Stood is not null)
            .OrderByDescending(item => item.Stood!.DecidedAtUtc)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefault();
    }
}
