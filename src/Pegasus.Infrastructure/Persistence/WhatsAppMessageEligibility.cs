using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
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

        if (WhatsAppContentTypes.IsNonContent(message.MessageType))
        {
            return WhatsAppLinkMessageOutcome.IneligibleType;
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

    /// <summary>
    /// Whether the automatic association is finished with the message, as the
    /// undecided listing reads it (<see cref="EfWhatsAppReads.RuleFinished"/>):
    /// every message but a photograph, and a photograph once its burst was set
    /// aside, or once its intake receipt exists and the record it originated
    /// has merged or was closed, or, with no record, no open Unidentified item
    /// holds it.
    /// </summary>
    internal static async Task<bool> RuleFinishedAsync(
        PegasusDbContext context,
        RetainedWhatsAppMessageEntity message,
        CancellationToken cancellationToken)
    {
        if (message.MessageType != WhatsAppContentTypes.Image || message.MediaBurstKey == WhatsAppBurstIntake.SkippedKey)
        {
            return true;
        }

        if (message.IntakeReceiptId is not { } receipt)
        {
            return false;
        }

        var records = context.Set<ImageIntakeEntity>().AsNoTracking().Where(item => item.OriginReceiptId == receipt);
        var merged = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase);
        var closed = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.StaffClosed);
        var states = await records.Select(item => item.LifecycleState).ToListAsync(cancellationToken);
        if (states.Count > 0)
        {
            return states.All(state => state == merged || state == closed);
        }

        var byReceipt = UnidentifiedOriginKind.Receipt.ToString();
        var open = UnidentifiedState.Open.ToString();
        return !await context.Set<UnidentifiedItemEntity>().AsNoTracking()
            .AnyAsync(item => item.OriginKind == byReceipt && item.OriginId == receipt && item.State == open, cancellationToken);
    }

    /// <summary>The mark store's name for the same outcome.</summary>
    internal static WhatsAppMarkOutcome MarkOutcomeOf(WhatsAppLinkMessageOutcome outcome) => outcome switch
    {
        WhatsAppLinkMessageOutcome.BurstPending => WhatsAppMarkOutcome.BurstPending,
        WhatsAppLinkMessageOutcome.IneligibleType => WhatsAppMarkOutcome.IneligibleType,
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
