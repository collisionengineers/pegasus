using System.Collections.Frozen;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The classifier's runs in this deployment's database. A run
/// is opened once and closed once: a second open or close under the same id
/// is answered as a replay and writes nothing. A run's messages are written
/// with its close, in the same commit.
/// </summary>
internal sealed class EfClassifierRunStore(IDbContextFactory<PegasusDbContext> contextFactory) : IClassifierRunStore
{
    public async Task<ClassifierRunRecorded> OpenAsync(ClassifierRunOpening opening, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(opening);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await context.Set<ClassifierRunEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == opening.RunId, cancellationToken);
        if (existing is not null)
        {
            RequireSameSource(existing, opening.Facts);
            return Recorded(existing, isReplay: true);
        }

        var entity = NewRun(opening.RunId, opening.Facts, opening.RecordedBy, opening.AtUtc);
        context.Set<ClassifierRunEntity>().Add(entity);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return Recorded(entity, isReplay: false);
        }
        catch (DbUpdateException exception) when (IsDuplicate(exception))
        {
            // Another open, or a close whose open never arrived, got there first.
            var winner = await ReadAsync(opening.RunId, cancellationToken);
            RequireSameSource(winner, opening.Facts);
            return Recorded(winner, isReplay: true);
        }
    }

    public async Task<ClassifierRunRecorded> CloseAsync(ClassifierRunClosing closing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(closing);
        // A close that lost an insert race to an open reads the run again and
        // closes it; after a bounded number of tries the duplicate is an error.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CloseOnceAsync(closing, cancellationToken);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaximumCloseAttempts)
            {
                // The failed context and its pending items have been disposed by CloseOnceAsync.
                // Read the winning close in a fresh context below.
            }
            catch (DbUpdateException exception) when (IsDuplicate(exception) && attempt < MaximumCloseAttempts)
            {
                // Read again below.
            }

            var winner = await ReadAsync(closing.RunId, cancellationToken);
            RequireSameSource(winner, closing.Facts);
            if (winner.FinishedAtUtc is not null)
            {
                return Recorded(winner, isReplay: true);
            }
        }
    }

    private const int MaximumCloseAttempts = 3;

    private async Task<ClassifierRunRecorded> CloseOnceAsync(ClassifierRunClosing closing, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<ClassifierRunEntity>()
            .SingleOrDefaultAsync(item => item.Id == closing.RunId, cancellationToken);
        if (entity is not null)
        {
            RequireSameSource(entity, closing.Facts);
        }

        if (entity is { FinishedAtUtc: not null })
        {
            return Recorded(entity, isReplay: true);
        }

        if (entity is null)
        {
            // The open never arrived: the run started when its close says it did.
            entity = NewRun(
                closing.RunId,
                closing.Facts,
                closing.RecordedBy,
                closing.AtUtc.AddMilliseconds(-closing.Result.DurationMs));
            context.Set<ClassifierRunEntity>().Add(entity);
        }

        var result = closing.Result;
        entity.FinishedAtUtc = closing.AtUtc;
        entity.Outcome = result.Outcome;
        entity.OutcomeKind = closing.Outcome.ToString();
        entity.Eligible = result.Eligible;
        entity.AwaitingDecision = result.AwaitingDecision;
        entity.CandidatesHidden = result.CandidatesHidden;
        entity.HiddenRuns = result.HiddenRuns;
        entity.Verdicts = result.Verdicts;
        entity.Failed = result.Failed;
        entity.Deferred = result.Deferred;
        entity.Acted = closing.Acted;
        entity.Turns = result.Turns;
        entity.CostUsd = result.CostUsd;
        entity.DurationMs = result.DurationMs;
        entity.Error = result.Error;
        entity.Summary = result.Summary;
        context.Set<ClassifierRunItemEntity>().AddRange(result.Items.Select((item, ordinal) => new ClassifierRunItemEntity
        {
            RunId = closing.RunId,
            Ordinal = ordinal,
            MessageId = item.MessageId,
            Action = item.Action.ToString(),
            Category = item.Category,
            CaseId = item.CaseId,
            CaseReference = item.CaseReference,
            Reason = item.Reason,
            Refusal = item.Refusal,
            OccurredAtUtc = item.OccurredAtUtc
        }));
        await context.SaveChangesAsync(cancellationToken);
        return Recorded(entity, isReplay: false);
    }

    public async Task<IReadOnlyList<ClassifierRunSummary>> ListAsync(
        ClassifierRunFilter filter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Set<ClassifierRunEntity>().AsNoTracking()
            .Where(item => item.StartedAtUtc >= filter.FromUtc && item.StartedAtUtc < filter.ToUtc);
        if (filter.Source is { } source)
        {
            var wire = ClassifierRunPolicy.WireName(source);
            query = query.Where(item => item.Source == wire);
        }

        var runningSince = filter.NowUtc - ClassifierRunPolicy.RunningWindow;
        query = filter.Outcome switch
        {
            null => query,
            ClassifierRunOutcome.Running => query.Where(item => item.FinishedAtUtc == null && item.StartedAtUtc >= runningSince),
            ClassifierRunOutcome.DidNotFinish => query.Where(item => item.FinishedAtUtc == null && item.StartedAtUtc < runningSince),
            { } outcome => query.Where(item => item.OutcomeKind == outcome.ToString())
        };
        if (filter.OnlyActed)
        {
            query = query.Where(item => item.Acted > 0);
        }

        var ordered = filter.OldestFirst
            ? query.OrderBy(item => item.StartedAtUtc).ThenBy(item => item.Id)
            : query.OrderByDescending(item => item.StartedAtUtc).ThenByDescending(item => item.Id);
        var runs = await ordered.Skip(filter.Skip).Take(filter.Take).ToArrayAsync(cancellationToken);
        if (runs.Length == 0)
        {
            return [];
        }

        var ids = runs.Select(run => run.Id).ToArray();
        var counts = (await context.Set<ClassifierRunItemEntity>().AsNoTracking()
                .Where(item => ids.Contains(item.RunId))
                .GroupBy(item => new { item.RunId, item.Action })
                .Select(group => new { group.Key.RunId, group.Key.Action, Count = group.Count() })
                .ToArrayAsync(cancellationToken))
            .GroupBy(row => row.RunId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyDictionary<ClassifierRunAction, int>)group
                    .Where(row => Enum.TryParse<ClassifierRunAction>(row.Action, out _))
                    .ToDictionary(row => Enum.Parse<ClassifierRunAction>(row.Action), row => row.Count));
        return [.. runs.Select(run => Summary(run, counts.GetValueOrDefault(run.Id) ?? NoActions))];
    }

    public async Task<ClassifierRunDetail?> GetAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var run = await context.Set<ClassifierRunEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == runId, cancellationToken);
        if (run is null)
        {
            return null;
        }

        var source = ClassifierRunPolicy.SourceFromWire(run.Source) ?? ClassifierRunSource.Mail;
        var items = await context.Set<ClassifierRunItemEntity>().AsNoTracking()
            .Where(item => item.RunId == runId)
            .OrderBy(item => item.Ordinal)
            .ToArrayAsync(cancellationToken);
        var messageIds = items.Select(item => item.MessageId).Distinct().ToArray();
        // The message as this deployment holds it: a mail message's subject and sender, or a WhatsApp message's chat and sender.
        // A mail message here opens from its route; a WhatsApp message's route is not built yet, so it shows as text.
        var opensFromHere = source == ClassifierRunSource.Mail;
        Dictionary<Guid, (string? Subject, string? Sender)> messages = source == ClassifierRunSource.WhatsApp
            ? (await (
                    from message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                    join chat in context.Set<WhatsAppChatEntity>() on message.ChatId equals chat.Id
                    where messageIds.Contains(message.Id)
                    select new { message.Id, Chat = chat.DisplayName, message.SenderDisplayName, message.SenderPhoneNormalized })
                .ToListAsync(cancellationToken))
                .ToDictionary(
                    item => item.Id,
                    item => (Subject: (string?)item.Chat, Sender: (string?)(item.SenderDisplayName ?? item.SenderPhoneNormalized)))
            : (await context.RetainedMailboxMessages.AsNoTracking()
                .Where(message => messageIds.Contains(message.Id))
                .Select(message => new { message.Id, message.Subject, message.SenderDisplayName, message.SenderAddress })
                .ToListAsync(cancellationToken))
                .ToDictionary(
                    message => message.Id,
                    message => (Subject: (string?)message.Subject, Sender: (string?)(message.SenderDisplayName ?? message.SenderAddress)));
        var views = items
            .Where(item => Enum.TryParse<ClassifierRunAction>(item.Action, out _))
            .Select(item =>
            {
                var message = messages.GetValueOrDefault(item.MessageId);
                return new ClassifierRunItemView(
                    new(
                        item.MessageId,
                        Enum.Parse<ClassifierRunAction>(item.Action),
                        item.Category,
                        item.CaseId,
                        item.CaseReference,
                        item.Reason,
                        item.Refusal,
                        item.OccurredAtUtc),
                    message.Subject,
                    message.Sender,
                    opensFromHere && messages.ContainsKey(item.MessageId));
            })
            .ToArray();
        var actions = views
            .GroupBy(view => view.Item.Action)
            .ToDictionary(group => group.Key, group => group.Count());
        return new(
            Summary(run, actions),
            new(run.DryRun, run.Model, run.Batch, run.ScanPages, run.MaxBudgetUsd, run.AgentVersion, source),
            run.Verdicts,
            run.Failed,
            run.Deferred,
            run.Turns,
            run.Error,
            run.Summary,
            run.RecordedBy,
            views,
            ItemsCut: false);
    }

    public async Task<ClassifierRunHealthFacts> HealthAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset dayStartUtc,
        DateTimeOffset monthStartUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var runs = context.Set<ClassifierRunEntity>().AsNoTracking();
        var recent = await runs
            .OrderByDescending(item => item.StartedAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(ClassifierRunPolicy.RecentRuns)
            .ToArrayAsync(cancellationToken);
        var dayAgo = nowUtc.AddHours(-24);
        var last24Hours = await runs.CountAsync(
            item => item.StartedAtUtc >= dayAgo && item.StartedAtUtc <= nowUtc,
            cancellationToken);
        var today = await runs.Where(item => item.StartedAtUtc >= dayStartUtc)
            .SumAsync(item => item.CostUsd, cancellationToken);
        var month = await runs.Where(item => item.StartedAtUtc >= monthStartUtc)
            .SumAsync(item => item.CostUsd, cancellationToken);
        return new(
            [.. recent.Select(run => Summary(run, NoActions))],
            last24Hours,
            today ?? 0m,
            month ?? 0m);
    }

    private static readonly FrozenDictionary<ClassifierRunAction, int> NoActions =
        FrozenDictionary<ClassifierRunAction, int>.Empty;

    private static ClassifierRunEntity NewRun(Guid runId, ClassifierRunFacts facts, string recordedBy, DateTimeOffset startedAtUtc) =>
        new()
        {
            Id = runId,
            StartedAtUtc = startedAtUtc,
            DryRun = facts.DryRun,
            Model = facts.Model,
            Batch = facts.Batch,
            ScanPages = facts.ScanPages,
            MaxBudgetUsd = facts.MaxBudgetUsd,
            AgentVersion = facts.AgentVersion,
            Source = ClassifierRunPolicy.WireName(facts.Source),
            RecordedBy = recordedBy
        };

    /// <summary>
    /// A run's identifier belongs to the classifier that opened it: the other
    /// classifier's open or close under it is refused, never recorded as a replay.
    /// </summary>
    private static void RequireSameSource(ClassifierRunEntity existing, ClassifierRunFacts facts)
    {
        var wire = ClassifierRunPolicy.WireName(facts.Source);
        if (!string.Equals(existing.Source, wire, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The run is already recorded as a {existing.Source} run, so a {wire} run cannot use its identifier.");
        }
    }

    private async Task<ClassifierRunEntity> ReadAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<ClassifierRunEntity>().AsNoTracking()
            .SingleAsync(item => item.Id == runId, cancellationToken);
    }

    private static ClassifierRunRecorded Recorded(ClassifierRunEntity entity, bool isReplay) =>
        new(entity.Id, entity.StartedAtUtc, entity.FinishedAtUtc, isReplay);

    // The summary's environment is the deployment's own; the caller names it.
    private static ClassifierRunSummary Summary(
        ClassifierRunEntity run,
        IReadOnlyDictionary<ClassifierRunAction, int> actions) =>
        new(
            run.Id,
            ClassifierRunEnvironment.Live,
            run.StartedAtUtc,
            run.FinishedAtUtc,
            run.DryRun,
            run.Outcome,
            run.FinishedAtUtc is not null && Enum.TryParse<ClassifierRunOutcome>(run.OutcomeKind, out var kind) ? kind : null,
            run.Eligible,
            run.AwaitingDecision,
            run.CandidatesHidden,
            run.HiddenRuns,
            run.CostUsd,
            run.DurationMs,
            actions,
            ClassifierRunPolicy.SourceFromWire(run.Source) ?? ClassifierRunSource.Mail);

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.GetBaseException() is SqlException { Number: 2601 or 2627 };
}
