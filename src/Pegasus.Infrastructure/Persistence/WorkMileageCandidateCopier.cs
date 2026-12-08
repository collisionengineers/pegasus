using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Copies evidence with the work snapshot without changing the source work.</summary>
internal static class WorkMileageCandidateCopier
{
    public static async Task<IReadOnlyList<Guid>> CopyAsync(
        PegasusDbContext context,
        Guid sourceWorkId,
        Guid destinationWorkId,
        CancellationToken cancellationToken)
    {
        var emptyStates = await context.WorkMileageEmptyStates.AsNoTracking()
            .Where(item => item.WorkId == sourceWorkId).ToListAsync(cancellationToken);
        foreach (var source in emptyStates)
        {
            context.WorkMileageEmptyStates.Add(new()
            {
                Id = Guid.NewGuid(), WorkId = destinationWorkId,
                Reason = source.Reason, RecordedAtUtc = source.RecordedAtUtc
            });
        }
        var sourceLedger = await WorkMileageLedger.LoadPersistedAsync(context, sourceWorkId, cancellationToken);
        var candidates = sourceLedger.Candidates;
        if (candidates.Count == 0)
        {
            return [];
        }

        var decisions = sourceLedger.Decisions;
        var destinationLedger = new WorkMileageLedger(context, destinationWorkId, [], []);
        var copiedIds = candidates.ToDictionary(item => item.Id, _ => Guid.NewGuid());
        foreach (var source in candidates)
        {
            var id = copiedIds[source.Id];
            destinationLedger.StageCandidate(new()
            {
                Id = id,
                WorkId = destinationWorkId,
                SourceKind = source.SourceKind,
                Rank = source.Rank,
                SourceIdentity = source.SourceIdentity,
                DataSourceKind = source.DataSourceKind,
                DataSourceLabel = source.DataSourceLabel,
                Occurrence = source.Occurrence,
                Value = source.Value,
                Unit = source.Unit,
                RawText = source.RawText,
                ObservedAtUtc = source.ObservedAtUtc,
                ReadingDateSource = source.ReadingDateSource,
                Qualifier = source.Qualifier,
                Registration = source.Registration,
                ArrivedWithInstruction = source.ArrivedWithInstruction,
                PickOnly = source.PickOnly,
                PickedCandidateId = source.PickedCandidateId is { } pickedId && copiedIds.TryGetValue(pickedId, out var copiedPick)
                    ? copiedPick : null,
                PolicyKey = source.PolicyKey,
                PolicyVersion = source.PolicyVersion
            });
        }
        foreach (var source in decisions)
        {
            destinationLedger.StageDecision(new()
            {
                Id = Guid.NewGuid(),
                CandidateId = copiedIds[source.CandidateId],
                Sequence = source.Sequence,
                CheckOutcome = source.CheckOutcome,
                CheckReason = source.CheckReason,
                CheckVerdict = source.CheckVerdict,
                FloorMiles = source.FloorMiles,
                CeilingMiles = source.CeilingMiles,
                ObservationId = source.ObservationId,
                Decision = source.Decision == "RecordedAfterReportSent" ? "Held" : source.Decision,
                DecisionReason = source.Decision == "RecordedAfterReportSent" ? "ReportBoundaryReset" : source.DecisionReason,
                DecidedAtUtc = source.DecidedAtUtc
            });
        }
        return [.. candidates.Where(candidate => decisions.Where(item => item.CandidateId == candidate.Id)
                .OrderByDescending(item => item.Sequence).FirstOrDefault()?.Decision == "RecordedAfterReportSent")
            .Select(candidate => copiedIds[candidate.Id])];
    }
}
