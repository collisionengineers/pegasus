using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Dismiss and Restore on a retained message (Inbox planning, 13 September).
/// The message row carries when and by whom it was dismissed; the act is one
/// action-history entry keyed by the operation, so a retried post returns the
/// committed state rather than writing a second entry. Neither act touches the
/// classification, the intake receipt or any link, and an open Unidentified item
/// is left open. Marking and removing Response Needed are recorded the same way.
/// </summary>
internal sealed class EfRetainedMailDismissalStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IRetainedMailDismissalStore, IRetainedMailResponseTagStore
{
    private const string AggregateType = "retained_mail";
    private const string DismissedEventKind = "retained_mail_dismissed";
    private const string RestoredEventKind = "retained_mail_restored";
    private const string MarkedEventKind = "retained_mail_response_needed";
    private const string UnmarkedEventKind = "retained_mail_response_needed_removed";

    public Task<RetainedMailDismissal?> DismissAsync(
        DismissRetainedMailRequest request,
        CancellationToken cancellationToken) =>
        ApplyAsync(request.MessageId, request.Actor, request.OperationKey, dismiss: true, cancellationToken);

    public Task<RetainedMailDismissal?> RestoreAsync(
        RestoreRetainedMailRequest request,
        CancellationToken cancellationToken) =>
        ApplyAsync(request.MessageId, request.Actor, request.OperationKey, dismiss: false, cancellationToken);

    public Task<RetainedMailResponseState?> MarkAsync(
        MarkResponseNeededRequest request,
        CancellationToken cancellationToken) =>
        ApplyResponseAsync(
            request.MessageId, request.Actor, request.OperationKey, MarkedEventKind, request.Reason, cancellationToken);

    public Task<RetainedMailResponseState?> RemoveAsync(
        RemoveResponseNeededRequest request,
        CancellationToken cancellationToken) =>
        ApplyResponseAsync(
            request.MessageId, request.Actor, request.OperationKey, UnmarkedEventKind, null, cancellationToken);

    private async Task<RetainedMailResponseState?> ApplyResponseAsync(
        Guid messageId,
        ActionActor actor,
        string operationKey,
        string eventKind,
        string? reason,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var message = await FindForUpdateAsync(context, messageId, cancellationToken);
        if (message is null)
        {
            return null;
        }

        var replay = await FindReplayAsync(
            context, messageId, actor, operationKey, eventKind, reason, cancellationToken);
        if (replay is not null)
        {
            var state = JsonSerializer.Deserialize<ResponseState>(replay.AfterJson ?? "{}")
                ?? throw new InvalidDataException("The persisted response tag replay is invalid.");
            await transaction.CommitAsync(cancellationToken);
            return state.ToResult(messageId, isReplay: true);
        }

        var before = ResponseState.Of(message);
        // The x on another copy of the e-mail removed the tag here too, so a
        // mark is answered as removed rather than recorded and never shown.
        if (eventKind == MarkedEventKind
            && before.RemovedAtUtc is null
            && await CopyRemovalAsync(context, message, cancellationToken) is { } removal)
        {
            before = before with { RemovedAtUtc = removal.RemovedAtUtc, RemovedBy = removal.RemovedBy };
        }

        // A removed tag never returns, and a tag already there is not set again,
        // so neither writes a second history entry.
        var unchanged = eventKind == MarkedEventKind
            ? before.MarkedAtUtc is not null || before.RemovedAtUtc is not null
            : before.RemovedAtUtc is not null;
        if (unchanged)
        {
            await transaction.CommitAsync(cancellationToken);
            return before.ToResult(messageId, isReplay: false);
        }

        var offered = eventKind == MarkedEventKind
            ? RetainedMailResponseTagPolicy.CanMark(
                EfRetainedMailboxMessageStore.ParseFolderScope(message.FolderScope))
            : RetainedMailResponseTagPolicy.CanRemove(
                await EfRetainedMailboxMessageStore.ResponseTagAsync(context, messageId, cancellationToken));
        if (!offered)
        {
            throw new RetainedMailResponseTagRefusedException(eventKind == MarkedEventKind
                ? "Only a received message can be marked Response Needed."
                : "The message does not show Response Needed, so there is no tag to remove.");
        }

        var now = timeProvider.GetUtcNow();
        if (eventKind == MarkedEventKind)
        {
            message.ResponseNeededAtUtc = now;
            message.ResponseNeededBySubjectId = actor.SubjectId;
        }
        else
        {
            message.ResponseNeededRemovedAtUtc = now;
            message.ResponseNeededRemovedBySubjectId = actor.SubjectId;
        }

        var after = ResponseState.Of(message);
        context.ActionHistory.Add(History(messageId, actor, operationKey, eventKind, now, reason, before, after));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after.ToResult(messageId, isReplay: false);
    }

    private static async Task<(DateTimeOffset? RemovedAtUtc, string? RemovedBy)?> CopyRemovalAsync(
        PegasusDbContext context,
        RetainedMailboxMessageEntity message,
        CancellationToken cancellationToken)
    {
        var inbox = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Inbox);
        if (message.FolderScope != inbox || message.CanonicalInternetMessageIdentity is not { } identity)
        {
            return null;
        }

        var removed = await context.RetainedMailboxMessages
            .AsNoTracking()
            .Where(item => item.Id != message.Id
                && item.FolderScope == inbox
                && item.CanonicalInternetMessageIdentity == identity
                && item.ResponseNeededRemovedAtUtc != null)
            .Select(item => new { item.ResponseNeededRemovedAtUtc, item.ResponseNeededRemovedBySubjectId })
            .FirstOrDefaultAsync(cancellationToken);
        return removed is null
            ? null
            : (removed.ResponseNeededRemovedAtUtc, removed.ResponseNeededRemovedBySubjectId);
    }

    private async Task<RetainedMailDismissal?> ApplyAsync(
        Guid messageId,
        ActionActor actor,
        string operationKey,
        bool dismiss,
        CancellationToken cancellationToken)
    {
        var eventKind = dismiss ? DismissedEventKind : RestoredEventKind;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Read committed, not serializable. The message row is taken UPDLOCK, HOLDLOCK
        // first, so every act on one message queues on it and a retried key then reads
        // the committed history. Nothing takes a key-range lock on ActionHistory: a
        // serializable read of an operation key that is not there holds RangeS-S over the
        // gap, and the insert behind it converts to RangeI-N, so two acts deadlocked on
        // one another whichever messages they carried (issue 835).
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var message = await FindForUpdateAsync(context, messageId, cancellationToken);
        if (message is null)
        {
            return null;
        }

        var replay = await FindReplayAsync(
            context, messageId, actor, operationKey, eventKind, reason: null, cancellationToken);
        if (replay is not null)
        {
            var state = JsonSerializer.Deserialize<DismissalState>(replay.AfterJson ?? "{}")
                ?? throw new InvalidDataException("The persisted dismissal replay is invalid.");
            await transaction.CommitAsync(cancellationToken);
            return new(messageId, state.DismissedAtUtc is not null, state.DismissedAtUtc, state.DismissedBy, IsReplay: true);
        }

        var now = timeProvider.GetUtcNow();
        var before = new DismissalState(message.DismissedAtUtc, message.DismissedBySubjectId);
        if (dismiss)
        {
            message.DismissedAtUtc = now;
            message.DismissedBySubjectId = actor.SubjectId;
        }
        else
        {
            message.DismissedAtUtc = null;
            message.DismissedBySubjectId = null;
        }

        var after = new DismissalState(message.DismissedAtUtc, message.DismissedBySubjectId);
        context.ActionHistory.Add(History(messageId, actor, operationKey, eventKind, now, null, before, after));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(messageId, after.DismissedAtUtc is not null, after.DismissedAtUtc, after.DismissedBy, IsReplay: false);
    }

    /// <summary>
    /// The committed act of this operation key, refusing a key used for another
    /// act. The index matches a key whatever its case, so what was recorded is
    /// compared again exactly.
    /// </summary>
    private static async Task<ActionHistoryEntity?> FindReplayAsync(
        PegasusDbContext context,
        Guid messageId,
        ActionActor actor,
        string operationKey,
        string eventKind,
        string? reason,
        CancellationToken cancellationToken)
    {
        var replay = await context.ActionHistory.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.AggregateType == AggregateType && item.CorrelationId == operationKey,
                cancellationToken);
        if (replay is not null
            && (replay.AggregateId != messageId.ToString("D")
                || replay.EventKind != eventKind
                || replay.ActorKind != actor.Kind.ToString()
                || replay.ActorSubjectId != actor.SubjectId
                || !string.Equals(replay.CorrelationId, operationKey, StringComparison.Ordinal)
                || !string.Equals(replay.Reason, reason, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The operation key was already used for a different act on a message.");
        }

        return replay;
    }

    private static ActionHistoryEntity History<TState>(
        Guid messageId,
        ActionActor actor,
        string operationKey,
        string eventKind,
        DateTimeOffset occurredAtUtc,
        string? reason,
        TState before,
        TState after) =>
        new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = messageId.ToString("D"),
            EventKind = eventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actor.Roles.OrderBy(role => role).Select(role => role.ToString())),
            OccurredAtUtc = occurredAtUtc,
            Outcome = "succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = JsonSerializer.Serialize(before),
            AfterJson = JsonSerializer.Serialize(after),
            PolicyVersion = "retained-mail-dismissal-v1"
        };

    private static Task<RetainedMailboxMessageEntity?> FindForUpdateAsync(
        PegasusDbContext context,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var messages = context.RetainedMailboxMessages;
        return context.Database.IsSqlServer()
            ? messages.FromSqlInterpolated(
                    $"SELECT * FROM [dbo].[RetainedMailboxMessages] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {messageId}")
                .SingleOrDefaultAsync(cancellationToken)
            : messages.SingleOrDefaultAsync(item => item.Id == messageId, cancellationToken);
    }

    private sealed record DismissalState(DateTimeOffset? DismissedAtUtc, string? DismissedBy);

    private sealed record ResponseState(
        DateTimeOffset? MarkedAtUtc,
        string? MarkedBy,
        DateTimeOffset? RemovedAtUtc,
        string? RemovedBy)
    {
        public static ResponseState Of(RetainedMailboxMessageEntity message) => new(
            message.ResponseNeededAtUtc,
            message.ResponseNeededBySubjectId,
            message.ResponseNeededRemovedAtUtc,
            message.ResponseNeededRemovedBySubjectId);

        public RetainedMailResponseState ToResult(Guid messageId, bool isReplay) =>
            new(messageId, MarkedAtUtc is not null, RemovedAtUtc is not null, isReplay);
    }
}
