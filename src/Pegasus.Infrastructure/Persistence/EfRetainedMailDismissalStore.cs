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
    internal const string AggregateType = "retained_mail";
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
        var marking = eventKind == MarkedEventKind;
        // Staff mark what the pages offer, a removed tag included. Otherwise a
        // removed tag is not removed twice, and for the Automation Actor it never
        // returns and a mark already there is not set again. An act that changes
        // nothing writes no history.
        var byStaff = marking && actor.Kind == ActorKind.Staff;
        var settled = !byStaff
            && (before.RemovedAtUtc is not null || (marking && before.MarkedAtUtc is not null));
        var shown = !settled && (byStaff || !marking)
            ? await EfRetainedMailboxMessageStore.ResponseSummaryAsync(context, messageId, cancellationToken)
            : null;
        var showing = byStaff && shown?.ResponseTag == RetainedMailResponseTag.ResponseNeeded;
        if (settled || showing)
        {
            await transaction.CommitAsync(cancellationToken);
            var unchanged = before.ToResult(messageId, isReplay: false);
            // A template's tag shows with no mark stored: it answers marked too.
            return showing ? unchanged with { IsMarked = true } : unchanged;
        }

        var received = RetainedMailResponseTagPolicy.CanMark(
            EfRetainedMailboxMessageStore.ParseFolderScope(message.FolderScope));
        var offered = shown is null
            ? received
            : byStaff
                ? shown.OffersResponseNeeded
                : RetainedMailResponseTagPolicy.CanRemove(shown.ResponseTag);
        if (!offered)
        {
            throw new RetainedMailResponseTagRefusedException(!marking
                ? "The message does not show Response Needed, so there is no tag to remove."
                : received
                    ? "The message has been answered, so it cannot be marked Response Needed."
                    : "Only a received message can be marked Response Needed.");
        }

        var now = timeProvider.GetUtcNow();
        if (marking)
        {
            message.ResponseNeededAtUtc = now;
            message.ResponseNeededBySubjectId = actor.SubjectId;
            // Only a member of staff reaches here with a removal to clear; the
            // history keeps it.
            message.ResponseNeededRemovedAtUtc = null;
            message.ResponseNeededRemovedBySubjectId = null;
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
    /// The committed act of this operation key on any message, refusing a key used for
    /// another act. The index matches a key whatever its case, so what was recorded is
    /// compared again exactly. Nothing makes a key unique across messages, so two acts made
    /// under it at once can both be recorded; the key then answers neither.
    /// </summary>
    internal static async Task<ActionHistoryEntity?> FindReplayAsync(
        PegasusDbContext context,
        Guid messageId,
        ActionActor actor,
        string operationKey,
        string eventKind,
        string? reason,
        CancellationToken cancellationToken)
    {
        var recorded = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == AggregateType && item.CorrelationId == operationKey)
            .Take(2)
            .ToArrayAsync(cancellationToken);
        if (recorded.Length > 1)
        {
            throw UsedForAnotherAct();
        }

        var replay = recorded.SingleOrDefault();
        if (replay is not null
            && (replay.AggregateId != messageId.ToString("D")
                || replay.EventKind != eventKind
                || replay.ActorKind != actor.Kind.ToString()
                || replay.ActorSubjectId != actor.SubjectId
                || !string.Equals(replay.CorrelationId, operationKey, StringComparison.Ordinal)
                || !string.Equals(replay.Reason, reason, StringComparison.Ordinal)))
        {
            throw UsedForAnotherAct();
        }

        return replay;
    }

    internal static InvalidOperationException UsedForAnotherAct() =>
        new("The operation key was already used for a different act on a message.");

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
