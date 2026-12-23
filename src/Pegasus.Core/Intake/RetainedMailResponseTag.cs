using Pegasus.Core.Identity;
using Pegasus.Core.Operations;

namespace Pegasus.Core.Intake;

/// <summary>
/// The tag a received e-mail shows: that it waits for an answer from us, or
/// that it has had one. docs/product/mailbox.md owns what sets each.
/// </summary>
public enum RetainedMailResponseTag
{
    None,
    ResponseNeeded,
    Replied
}

/// <summary>What an answer to one received e-mail would name, and who it would go to.</summary>
public sealed record RetainedMailReplyTarget(
    IReadOnlyList<string> MessageIdentities,
    IReadOnlyList<string> WriterAddresses)
{
    /// <summary>
    /// A staff forward with a proven original sender was written by that sender,
    /// and an answer to it names the message that was forwarded, the first one
    /// the forward names. Any other e-mail was written by its From, who may ask
    /// for the answer at its Reply-To, and is named by its own Message-ID.
    /// </summary>
    public static RetainedMailReplyTarget For(
        string? messageIdentity,
        IReadOnlyList<string> namedIdentities,
        string? senderAddress,
        string? effectiveSenderAddress,
        IReadOnlyList<string> replyToAddresses)
    {
        ArgumentNullException.ThrowIfNull(namedIdentities);
        ArgumentNullException.ThrowIfNull(replyToAddresses);
        var forwardedFrom = PrincipalMailRoutePolicy.StaffForwardOriginalSender(senderAddress, effectiveSenderAddress);
        IEnumerable<string?> identities = forwardedFrom is null
            ? [messageIdentity]
            : [messageIdentity, namedIdentities.Count > 0 ? namedIdentities[0] : null];
        IEnumerable<string?> writers = forwardedFrom is null
            ? [senderAddress, .. replyToAddresses]
            : [forwardedFrom];
        return new(Present(identities), Present(writers));
    }

    private static string[] Present(IEnumerable<string?> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim())
            .ToArray();
}

/// <summary>
/// One kept Sent item: the Message-IDs it names and who it went to (To and Cc).
/// A reply header drops the angle brackets a retained Message-ID may keep, so
/// whoever builds this offers each named identity in both forms.
/// </summary>
public sealed record RetainedMailSentItem(
    IReadOnlyList<string> NamedIdentities,
    IReadOnlyList<string> Recipients);

/// <summary>One Pegasus Reply or Reply all on the e-mail that was observed Sent.</summary>
public sealed record RetainedMailSentReply(
    StaffMailPurpose Purpose,
    IReadOnlyList<string> Recipients);

/// <summary>What has been said about whether one e-mail needs a response.</summary>
public sealed record RetainedMailResponseMarks(
    bool TemplateNeedsResponse,
    bool Marked,
    bool Removed);

public static class RetainedMailResponseTagPolicy
{
    /// <summary>
    /// Replied is a reply from our mailboxes to the person who wrote. A Sent
    /// item counts when it names the e-mail and goes to that person, so passing
    /// it on to someone else does not. A Pegasus report send answers the
    /// e-mail whoever the Principal's reports address is; any other Pegasus
    /// reply must go to the writer, as a chaser to a garage does not.
    /// </summary>
    public static bool IsReplied(
        RetainedMailReplyTarget target,
        IEnumerable<RetainedMailSentItem> sentItems,
        IEnumerable<RetainedMailSentReply> sentReplies)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(sentItems);
        ArgumentNullException.ThrowIfNull(sentReplies);
        return sentReplies.Any(reply => reply.Purpose == StaffMailPurpose.CaseReport
                || GoesToWriter(target, reply.Recipients))
            || sentItems.Any(item => item.NamedIdentities.Any(named =>
                    target.MessageIdentities.Contains(named, StringComparer.Ordinal))
                && GoesToWriter(target, item.Recipients));
    }

    /// <summary>
    /// Replied takes the place of Response Needed, and only there: an e-mail
    /// that never had that tag shows neither, however it was answered. A removed
    /// tag shows as neither until a member of staff adds it again.
    /// </summary>
    public static RetainedMailResponseTag Resolve(bool isReplied, RetainedMailResponseMarks marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        if (marks.Removed || !(marks.TemplateNeedsResponse || marks.Marked))
        {
            return RetainedMailResponseTag.None;
        }

        return isReplied ? RetainedMailResponseTag.Replied : RetainedMailResponseTag.ResponseNeeded;
    }

    /// <summary>Only a received e-mail can be marked; the Automation Actor may mark one already answered.</summary>
    public static bool CanMark(MailFolderScope folder) => folder == MailFolderScope.Inbox;

    /// <summary>
    /// Staff are offered the tag on a received e-mail that shows none and has
    /// had no answer, one whose tag was removed included.
    /// </summary>
    public static bool CanAdd(MailFolderScope folder, bool isReplied, RetainedMailResponseTag shown) =>
        CanMark(folder) && !isReplied && shown == RetainedMailResponseTag.None;

    /// <summary>The x is offered on Response Needed and on nothing else.</summary>
    public static bool CanRemove(RetainedMailResponseTag shown) => shown == RetainedMailResponseTag.ResponseNeeded;

    private static bool GoesToWriter(RetainedMailReplyTarget target, IReadOnlyList<string> recipients) =>
        recipients.Any(recipient => target.WriterAddresses.Contains(recipient.Trim(), StringComparer.OrdinalIgnoreCase));
}

/// <param name="Reason">The Automation Actor's reason; staff give none.</param>
public sealed record MarkResponseNeededRequest(
    Guid MessageId,
    ActionActor Actor,
    string? Reason,
    string OperationKey);

public sealed record RemoveResponseNeededRequest(
    Guid MessageId,
    ActionActor Actor,
    string OperationKey);

/// <summary>
/// The message's Response Needed state after the act, or as replayed. A member
/// of staff's mark on a message already showing the tag answers marked,
/// whatever set it.
/// </summary>
public sealed record RetainedMailResponseState(
    Guid MessageId,
    bool IsMarked,
    bool IsRemoved,
    bool IsReplay);

/// <summary>A new act on the tag that no page offers on this e-mail.</summary>
public sealed class RetainedMailResponseTagRefusedException(string message) : InvalidOperationException(message);

public interface IRetainedMailResponseTagStore
{
    /// <summary>
    /// Null when the message is not retained. For the Automation Actor a message
    /// already marked, or whose tag was removed, is left as it is. A member of
    /// staff's mark puts a removed tag back and leaves a message already showing
    /// it as it is, answering marked. A new act the tag does not offer throws
    /// <see cref="RetainedMailResponseTagRefusedException"/> and writes nothing.
    /// </summary>
    Task<RetainedMailResponseState?> MarkAsync(
        MarkResponseNeededRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Null when the message is not retained. A tag already removed is left as
    /// it is. On a message not showing Response Needed it throws
    /// <see cref="RetainedMailResponseTagRefusedException"/> and writes nothing.
    /// </summary>
    Task<RetainedMailResponseState?> RemoveAsync(
        RemoveResponseNeededRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// The judgement that an e-mail needs a response: a member of staff's, or the
/// Automation Actor's with its reason.
/// </summary>
public sealed class MarkResponseNeeded(IRetainedMailResponseTagStore store)
{
    public const int MaximumReasonLength = 500;

    private readonly IRetainedMailResponseTagStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<RetainedMailResponseState?> ExecuteAsync(
        MarkResponseNeededRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = RetainedMailDismissalPolicy.RequireCasework(request.Actor, request.MessageId, request.OperationKey);
        string? reason = null;
        if (request.Actor.Kind == ActorKind.Automation)
        {
            reason = request.Reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > MaximumReasonLength)
            {
                throw new ArgumentException($"A reason of 1 to {MaximumReasonLength} characters is required.", nameof(request));
            }
        }

        return _store.MarkAsync(request with { Reason = reason, OperationKey = key }, cancellationToken);
    }
}

/// <summary>
/// The x on Response Needed: anyone who can work Cases removes the tag for
/// everyone.
/// </summary>
public sealed class RemoveResponseNeeded(IRetainedMailResponseTagStore store)
{
    private readonly IRetainedMailResponseTagStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<RetainedMailResponseState?> ExecuteAsync(
        RemoveResponseNeededRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = RetainedMailDismissalPolicy.RequireCasework(request.Actor, request.MessageId, request.OperationKey);
        return _store.RemoveAsync(request with { OperationKey = key }, cancellationToken);
    }
}
