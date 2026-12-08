using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What a WhatsApp link or mark that acts only on what its caller read checks
/// a message for, under the lock every writer of a message's Case links and
/// decision takes first: still undecided, not revoked, no link in any state,
/// in a chat the chat list shows by default, at the version the caller read,
/// and not one the automatic association is about to link elsewhere. The link
/// store, the mark store and the rule's own link read the same rows the same
/// way, so a decision and a link on one message stand in order.
/// </summary>
internal static class WhatsAppMessageEligibility
{
    /// <summary>
    /// The message rows, read <c>UPDLOCK, HOLDLOCK</c> for the rest of the
    /// caller's transaction: a second writer of any of them waits until the
    /// first commits, then reads what it left.
    /// </summary>
    internal static async Task<Dictionary<Guid, RetainedWhatsAppMessageEntity>> LockAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> messageIds,
        bool track,
        CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
        {
            return [];
        }

        var ids = messageIds.Distinct().ToArray();
        var parameters = new SqlParameter[ids.Length];
        for (var index = 0; index < ids.Length; index++)
        {
            parameters[index] = new SqlParameter($"p{index}", ids[index]);
        }

        var placeholders = string.Join(", ", ids.Select((_, index) => $"@p{index}"));
        var query = context.Set<RetainedWhatsAppMessageEntity>().FromSqlRaw(
            $"SELECT * FROM [RetainedWhatsAppMessages] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] IN ({placeholders})",
            parameters);
        if (!track)
        {
            query = query.AsNoTracking();
        }

        return await query.ToDictionaryAsync(message => message.Id, cancellationToken);
    }

    /// <summary>Which of the chats the chat list shows by default: not one the audit called private or CE internal.</summary>
    internal static async Task<HashSet<Guid>> ShownChatIdsAsync(
        PegasusDbContext context,
        IEnumerable<Guid> chatIds,
        CancellationToken cancellationToken)
    {
        var ids = chatIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return (await EfWhatsAppReads.ShownByDefault(context.Set<WhatsAppChatEntity>().AsNoTracking())
                .Where(chat => ids.Contains(chat.Id))
                .Select(chat => chat.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    /// <summary>
    /// What the automatic association would link the message to now: the one
    /// Case its signals agree on, or null when they do not settle on one.
    /// </summary>
    internal static async Task<WhatsAppAssociationTarget?> RuleTargetAsync(
        PegasusDbContext context,
        Guid messageId,
        CancellationToken cancellationToken) =>
        await EfWhatsAppCaseAssociationStore.ReadEvidenceWithAsync(context, messageId, cancellationToken) is { } evidence
            ? WhatsAppCaseAssociationPolicy.SelectTarget(evidence)
            : null;

    /// <summary>
    /// Why the message cannot be acted on as read, from what it is now: revoked,
    /// decided, in a hidden chat or at another version than the caller read.
    /// Null when none of these holds; the caller's own link and rule checks
    /// follow.
    /// </summary>
    internal static WhatsAppLinkMessageOutcome? OutcomeOf(
        RetainedWhatsAppMessageEntity message,
        bool chatShown,
        long expectedVersion)
    {
        if (message.RevokedAtUtc is not null)
        {
            return WhatsAppLinkMessageOutcome.Revoked;
        }

        if (!string.Equals(message.TriageDisposition, EfWhatsAppStore.UndecidedDisposition, StringComparison.Ordinal))
        {
            return WhatsAppLinkMessageOutcome.Decided;
        }

        if (!chatShown)
        {
            return WhatsAppLinkMessageOutcome.HiddenChat;
        }

        return message.Version == expectedVersion ? null : WhatsAppLinkMessageOutcome.Changed;
    }

    /// <summary>The mark store's name for the same outcome.</summary>
    internal static WhatsAppMarkOutcome MarkOutcomeOf(WhatsAppLinkMessageOutcome outcome) => outcome switch
    {
        WhatsAppLinkMessageOutcome.Revoked => WhatsAppMarkOutcome.Revoked,
        WhatsAppLinkMessageOutcome.Decided => WhatsAppMarkOutcome.AlreadyDecided,
        WhatsAppLinkMessageOutcome.HiddenChat => WhatsAppMarkOutcome.HiddenChat,
        WhatsAppLinkMessageOutcome.Changed => WhatsAppMarkOutcome.Changed,
        WhatsAppLinkMessageOutcome.RulePointsElsewhere => WhatsAppMarkOutcome.RulePointsElsewhere,
        WhatsAppLinkMessageOutcome.WasUnlinked => WhatsAppMarkOutcome.WasUnlinked,
        WhatsAppLinkMessageOutcome.StandsLinked => WhatsAppMarkOutcome.StandsLinked,
        WhatsAppLinkMessageOutcome.NotFound => WhatsAppMarkOutcome.NotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Not a refusal the mark store reports.")
    };
}
