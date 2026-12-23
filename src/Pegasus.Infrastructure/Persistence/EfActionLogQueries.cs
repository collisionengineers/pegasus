using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfActionLogQueries(IDbContextFactory<PegasusDbContext> contextFactory) : IActionLogQueries
{
    public async Task<ActionLogPage> ListAsync(ActionLogFilter filter, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var offset = (filter.Page - 1) * filter.PageSize;
        var actionQuery = ActionHistory(context, filter).AsNoTracking().Where(item =>
            item.OccurredAtUtc >= filter.FromUtc
            && item.OccurredAtUtc < filter.ToUtc
            && item.EventKind != EfRepairSpecificationStore.SourceHashReplayEventType);
        var securityQuery = context.SecurityEvents.AsNoTracking().Where(item =>
            item.OccurredAtUtc >= filter.FromUtc && item.OccurredAtUtc < filter.ToUtc);

        if (filter.Area is { } area)
        {
            actionQuery = actionQuery.Where(item => item.AggregateType == area);
            securityQuery = area == "Security"
                ? securityQuery
                : securityQuery.Where(_ => false);
        }
        if (filter.Actor is { } actor)
        {
            actionQuery = actionQuery.Where(item => item.ActorSubjectId == actor);
            // A security event names both the acting principal and the account
            // it landed on, and the operator asking about a person wants either.
            securityQuery = securityQuery.Where(item =>
                item.ActorSubjectId == actor || item.SubjectId == actor);
        }
        if (filter.ActingActor is { } actingActor)
        {
            actionQuery = actionQuery.Where(item => item.ActorSubjectId == actingActor);
            securityQuery = securityQuery.Where(item => item.ActorSubjectId == actingActor);
        }
        if (filter.ActorType is { } actorType)
        {
            actionQuery = actionQuery.Where(item => item.ActorKind == actorType);
            securityQuery = securityQuery.Where(item => item.ActorKind == actorType);
        }
        if (filter.Result is { } result)
        {
            actionQuery = actionQuery.Where(item => item.Outcome == result);
            securityQuery = securityQuery.Where(item => item.Outcome == result);
        }
        if (filter.Operation is { } operation)
        {
            actionQuery = actionQuery.Where(item => item.EventKind == operation);
            securityQuery = securityQuery.Where(item => item.Type == operation);
        }
        if (filter.Record is { } record)
        {
            actionQuery = actionQuery.Where(item => item.AggregateId == record);
            securityQuery = securityQuery.Where(item => item.SubjectId == record);
        }
        if (filter.CorrelationId is { } correlationId)
        {
            actionQuery = actionQuery.Where(item => item.CorrelationId == correlationId);
            securityQuery = securityQuery.Where(item => item.CorrelationId == correlationId);
        }
        if (filter.SearchText is { } searchText)
        {
            if (searchText.All(character => character is >= ' ' and <= '~'))
            {
                var upperSearchText = searchText.ToUpperInvariant();
                // Binary matching can differ from linguistic matching where a stored value holds a non-ASCII character.
#pragma warning disable CA1304, CA1311 // EF translates only the parameterless ToUpper, to SQL UPPER; no .NET culture is used.
                actionQuery = actionQuery.Where(item => EF.Functions.Collate(
                    (item.AggregateType + "\u001f" + item.AggregateId + "\u001f" + item.EventKind
                        + "\u001f" + item.ActorSubjectId + "\u001f" + item.Outcome
                        + "\u001f" + item.CorrelationId).ToUpper(),
                    PegasusDbContext.BinaryCollation).Contains(upperSearchText));
#pragma warning restore CA1304, CA1311
            }
            else
            {
                actionQuery = actionQuery.Where(item =>
                    item.AggregateType.Contains(searchText) || item.AggregateId.Contains(searchText)
                    || item.EventKind.Contains(searchText) || item.ActorSubjectId.Contains(searchText)
                    || item.Outcome.Contains(searchText) || item.CorrelationId.Contains(searchText));
            }
            securityQuery = securityQuery.Where(item =>
                item.Type.Contains(searchText) || item.SubjectId.Contains(searchText)
                || item.Outcome.Contains(searchText) || item.CorrelationId.Contains(searchText)
                || (item.ReasonCode != null && item.ReasonCode.Contains(searchText))
                || (item.ActorSubjectId != null && item.ActorSubjectId.Contains(searchText)));
        }

        var actions = actionQuery
            .Select(item => new
            {
                item.Id,
                Area = item.AggregateType,
                Operation = item.EventKind,
                Reference = item.AggregateId,
                Actor = item.ActorSubjectId,
                ActorKind = (string?)item.ActorKind,
                item.OccurredAtUtc,
                Result = item.Outcome,
                item.CorrelationId
            });
        var securityEvents = securityQuery
            .Select(item => new
            {
                item.Id,
                Area = "Security",
                Operation = item.Type,
                Reference = item.SubjectId,
                // The acting principal when the writer recorded one; a row
                // written before the columns existed falls back to its subject
                // and carries no kind, which the reader labels by event type
                // instead of guessing at a person.
                Actor = item.ActorSubjectId ?? item.SubjectId,
                ActorKind = item.ActorKind,
                item.OccurredAtUtc,
                Result = item.Outcome,
                item.CorrelationId
            });

        // The overall page can contain at most offset + page size + one
        // rows from either source. Limit each ordered branch before UNION ALL
        // so the actor/time index can stop without sorting the whole history.
        var branchLimit = checked(offset + filter.PageSize + 1);
        actions = filter.OldestFirst
            ? actions.OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.Id).Take(branchLimit)
            : actions.OrderByDescending(item => item.OccurredAtUtc).ThenByDescending(item => item.Id).Take(branchLimit);
        securityEvents = filter.OldestFirst
            ? securityEvents.OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.Id).Take(branchLimit)
            : securityEvents.OrderByDescending(item => item.OccurredAtUtc).ThenByDescending(item => item.Id).Take(branchLimit);

        var rows = await (filter.OldestFirst
                ? actions.Concat(securityEvents).OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.Id)
                : actions.Concat(securityEvents).OrderByDescending(item => item.OccurredAtUtc).ThenByDescending(item => item.Id))
            .Skip(offset).Take(filter.PageSize + 1)
            .Select(item => new ActionLogRow(item.Id, item.Area, item.Operation,
                item.Reference, item.Actor, item.OccurredAtUtc, item.Result,
                item.CorrelationId, item.ActorKind))
            .ToArrayAsync(cancellationToken);
        var hasMore = rows.Length > filter.PageSize;
        return new(hasMore ? rows[..filter.PageSize] : rows, hasMore);
    }

    /// <summary>
    /// A text search has to read every entry of its period, and left alone it
    /// read them from the table itself, whose rows carry each act's before and
    /// after JSON. The hint reads the actor index instead: it holds every
    /// column the log shows and searches, in a tenth of the pages. A record or
    /// correlation filter has its own index and is left to the optimiser.
    /// </summary>
    private static IQueryable<ActionHistoryEntity> ActionHistory(PegasusDbContext context, ActionLogFilter filter) =>
        filter is { SearchText: not null, Record: null, CorrelationId: null }
            ? context.ActionHistory.FromSqlRaw(
                "SELECT * FROM [ActionHistory] WITH (INDEX([IX_ActionHistory_ActorSubjectId_OccurredAtUtc_Id]))")
            : context.ActionHistory;
}
