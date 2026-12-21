using System.Text.Json;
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
    /// first commits, then reads what it left. The ids go in as one JSON
    /// parameter, so the statement is a constant.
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

        var query = Locked(context, messageIds);
        if (!track)
        {
            query = query.AsNoTracking();
        }

        return await query.ToDictionaryAsync(message => message.Id, cancellationToken);
    }

    // A batch association needs only the identities and timestamps, not
    // the thumbnails and text the interactive commands also use.
    internal static IQueryable<RetainedWhatsAppMessageEntity> Locked(
        PegasusDbContext context, IReadOnlyCollection<Guid> messageIds) =>
        context.Set<RetainedWhatsAppMessageEntity>().FromSqlRaw(
            // An update-lock scan of this table can block even a mark in an
            // unrelated chat. Lock the requested keys through the primary key.
            """
            SELECT * FROM [RetainedWhatsAppMessages] WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
            WHERE [Id] IN (SELECT [Id] FROM OPENJSON(@ids) WITH ([Id] uniqueidentifier '$'))
            """,
            Ids(messageIds));

    // Every insert first locks the message and an ended link keeps its
    // row. Reading link history at READ COMMITTED under those locks avoids
    // a serializable scan locking the gaps other chats need for inserts.
    internal static Task<HashSet<Guid>> PreviouslyLinkedAsync(
        PegasusDbContext context, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken) =>
        context.Set<WhatsAppMessageCaseLinkEntity>().FromSqlRaw(
                """
                SELECT * FROM [WhatsAppMessageCaseLinks] WITH (READCOMMITTED)
                WHERE [MessageId] IN (SELECT [Id] FROM OPENJSON(@ids) WITH ([Id] uniqueidentifier '$'))
                """,
                Ids(messageIds))
            .Select(link => link.MessageId)
            .ToHashSetAsync(cancellationToken);

    private static SqlParameter Ids(IReadOnlyCollection<Guid> messageIds) =>
        new("ids", System.Data.SqlDbType.NVarChar, -1)
        {
            // Give overlapping batches the same key order whatever order
            // the caller selected the messages in.
            Value = JsonSerializer.Serialize(messageIds.Distinct().Order().ToArray())
        };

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
    /// Whether nothing more can come of the message's intake, as the undecided
    /// listing reads it (<see cref="EfWhatsAppReads.RuleFinished"/>): every
    /// message but a photograph, and a photograph once its burst was set aside,
    /// or once its receipt exists with no Image Intake record of its receipt or
    /// of a submission group it belongs to awaiting a Case, no Unidentified
    /// item of either open, every member each of its groups declares arrived,
    /// and every intake work item of its staged receipts and of its groups'
    /// members' completed or failed for good.
    /// </summary>
    internal static async Task<bool> RuleFinishedAsync(
        PegasusDbContext context,
        RetainedWhatsAppMessageEntity message,
        CancellationToken cancellationToken)
    {
        if (message.MessageType != WhatsAppContentTypes.Image
            || message.MediaBurstKey == WhatsAppBurstIntake.SkippedKey
            || message.MediaBurstKey == WhatsAppBurstIntake.AlreadyHeldKey)
        {
            return true;
        }

        if (message.IntakeReceiptId is not { } receipt)
        {
            return false;
        }

        // The submission groups the receipt belongs to, through the evaluation
        // of the staged receipt of each of their members; then every staged
        // receipt of those groups, so a member's finished work does not pass
        // another's still-running intake in the same burst.
        var ownStaged = await context.Set<IntakeEvaluationEntity>().AsNoTracking()
            .Where(evaluation => evaluation.ProcessedReceiptId == receipt)
            .Select(evaluation => evaluation.StagedReceiptId)
            .ToListAsync(cancellationToken);
        var ownGroups = await context.Set<IntakeSubmissionGroupMemberEntity>().AsNoTracking()
            .Where(member => ownStaged.Contains(member.StagedReceiptId))
            .Select(member => member.GroupId)
            .ToListAsync(cancellationToken);
        var groups = ownGroups.Distinct().ToArray();
        var staged = ownStaged.ToList();
        if (groups.Length > 0)
        {
            var present = await context.Set<IntakeSubmissionGroupMemberEntity>().AsNoTracking()
                .Where(member => groups.Contains(member.GroupId))
                .Select(member => new { member.GroupId, member.StagedReceiptId })
                .ToListAsync(cancellationToken);
            staged.AddRange(present.Select(member => member.StagedReceiptId));

            // Every member a group declares has arrived, unless the group was discarded.
            var expected = await context.Set<IntakeSubmissionGroupEntity>().AsNoTracking()
                .Where(group => groups.Contains(group.Id) && group.DiscardedAtUtc == null)
                .Select(group => new { group.Id, group.ExpectedMemberCount })
                .ToListAsync(cancellationToken);
            if (expected.Any(group => group.ExpectedMemberCount > present.Count(member => member.GroupId == group.Id)))
            {
                return false;
            }
        }

        var groupIds = groups.Select(id => (Guid?)id).ToArray();
        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        if (await context.Set<ImageIntakeEntity>().AsNoTracking().AnyAsync(
                record => (record.OriginReceiptId == receipt || groupIds.Contains(record.SubmissionGroupId))
                    && record.LifecycleState == awaiting,
                cancellationToken))
        {
            return false;
        }

        var byReceipt = UnidentifiedOriginKind.Receipt.ToString();
        var byGroup = UnidentifiedOriginKind.SubmissionGroup.ToString();
        var open = UnidentifiedState.Open.ToString();
        if (await context.Set<UnidentifiedItemEntity>().AsNoTracking().AnyAsync(
                item => ((item.OriginKind == byReceipt && item.OriginId == receipt)
                        || (item.OriginKind == byGroup && groupIds.Contains(item.OriginId)))
                    && item.State == open,
                cancellationToken))
        {
            return false;
        }

        var work = context.Set<IntakeWorkItemEntity>().AsNoTracking().Where(item =>
            item.ProcessedReceiptId == receipt || staged.Contains(item.StagedReceiptId));
        if (!await work.AnyAsync(cancellationToken))
        {
            // The routing has not reached the receipt yet.
            return false;
        }

        var completed = EfIntakeWorkStore.ToCode(IntakeWorkState.Completed);
        var failed = EfIntakeWorkStore.ToCode(IntakeWorkState.Failed);
        return !await work.AnyAsync(item => item.State != completed && item.State != failed, cancellationToken);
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
