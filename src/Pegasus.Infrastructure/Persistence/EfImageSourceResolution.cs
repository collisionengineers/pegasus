using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>A kept message that a member token names, with what its source read needs.</summary>
internal sealed record ResolvedBurstMessage(
    Guid Id,
    string? MediaBurstKey,
    Guid ChatId,
    DateTimeOffset TimestampUtc,
    DateTimeOffset? RevokedAtUtc,
    bool FromMe,
    bool IsCollisionEngineersSender,
    string? SenderDisplayName,
    string? SenderPhoneNormalized);

/// <summary>The retained, unrevoked chat the record shows. A triage mark is immaterial.</summary>
internal sealed record IntakeChatWindow(Guid ChatId, DateTimeOffset From, DateTimeOffset Through, Guid[] Members)
{
    public IQueryable<RetainedWhatsAppMessageEntity> Messages(PegasusDbContext context) =>
        context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .Where(message => message.ChatId == ChatId && message.RevokedAtUtc == null
                && message.TimestampUtc >= From && message.TimestampUtc <= Through);
}

/// <summary>
/// The one way a member token names a chat: through its first message, which
/// the token names by its id, kept and unrevoked. The first message is the
/// anchor whether or not the running sweep has marked it; a burst's other
/// messages count only beside an extant, unrevoked first message of their own
/// chat, so a first message gone or revoked (marked or not) leaves its token
/// naming nothing, whatever siblings survive.
/// </summary>
internal static class EfImageSourceResolution
{
    /// <summary>
    /// The kept messages the <paramref name="tokens"/> name, oldest first: each
    /// token's first message, and the marked, unrevoked messages of its chat.
    /// </summary>
    internal static async Task<IReadOnlyList<ResolvedBurstMessage>> ResolveAsync(
        PegasusDbContext context,
        IReadOnlyCollection<string> tokens,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens.Count == 0)
        {
            return [];
        }

        // One read: every message that is a token's first message, or that
        // carries a token as its mark. The anchoring is decided on its rows.
        var firstIds = tokens
            .Select(token => WhatsAppBurstIntake.TryReadFirstMessageId(token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var rows = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => firstIds.Contains(message.Id)
                || (message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey)))
            .Select(message => new ResolvedBurstMessage(
                message.Id,
                message.MediaBurstKey,
                message.ChatId,
                message.TimestampUtc,
                message.RevokedAtUtc,
                message.FromMe,
                message.IsCollisionEngineersSender,
                message.SenderDisplayName,
                message.SenderPhoneNormalized))
            .ToListAsync(cancellationToken);

        var anchors = firstIds
            .Select(firstId => rows.FirstOrDefault(message => message.Id == firstId))
            .Where(message => message is { RevokedAtUtc: null })
            .Select(message => message!)
            .ToArray();
        if (anchors.Length == 0)
        {
            return [];
        }

        var anchorIds = anchors.Select(message => message.Id).ToHashSet();
        var chats = anchors.Select(message => message.ChatId).ToHashSet();
        return [.. rows
            .Where(message => anchorIds.Contains(message.Id)
                || (message.MediaBurstKey is { } key
                    && tokens.Contains(key)
                    && message.RevokedAtUtc == null
                    && chats.Contains(message.ChatId)))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)];
    }

    internal static async Task<IntakeChatWindow?> WindowAsync(
        PegasusDbContext context,
        IReadOnlyCollection<string> tokens,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(context, tokens, cancellationToken);
        if (resolved.Count == 0)
        {
            return null;
        }
        var burst = resolved.Where(message => message.ChatId == resolved[0].ChatId).ToArray();
        return await WindowAsync(context, tokens, burst, cancellationToken);
    }

    internal static async Task<IntakeChatWindow> WindowAsync(
        PegasusDbContext context,
        IReadOnlyCollection<string> tokens,
        ResolvedBurstMessage[] chatBurst,
        CancellationToken cancellationToken)
    {
        // Before every burst member is marked, ResolveAsync may return only
        // the anchored first row. Any remaining canonical member tokens of
        // that anchored burst carry their actual image time on their
        // WhatsApp intake receipts (unique index on channel + token), so
        // the ±15-minute window is still measured from the actual last image.
        var markedTokens = chatBurst
            .Where(message => !string.IsNullOrWhiteSpace(message.MediaBurstKey))
            .Select(message => message.MediaBurstKey!)
            .ToHashSet(StringComparer.Ordinal);
        var anchorIds = chatBurst.Select(message => message.Id).ToHashSet();
        var missingTokens = tokens
            .Where(token => !markedTokens.Contains(token)
                && WhatsAppBurstIntake.TryReadFirstMessageId(token, out var firstId)
                && anchorIds.Contains(firstId)
                && !string.Equals(token, WhatsAppBurstIntake.GroupToken(firstId), StringComparison.Ordinal))
            .ToArray();
        var burstTimes = chatBurst.Select(message => message.TimestampUtc).ToList();
        if (missingTokens.Length > 0)
        {
            var whatsappChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
            var receiptTimes = await context.IntakeReceipts
                .AsNoTracking()
                .Where(receipt => receipt.SourceChannel == whatsappChannel
                    && missingTokens.Contains(receipt.ExternalReceiptToken))
                .Select(receipt => receipt.ReceivedAtUtc)
                .ToListAsync(cancellationToken);
            burstTimes.AddRange(receiptTimes);
        }

        var windowFrom = burstTimes.Min() - ImageIntakeSource.CorrespondenceWindow;
        var windowTo = burstTimes.Max() + ImageIntakeSource.CorrespondenceWindow;
        return new(chatBurst[0].ChatId, windowFrom, windowTo, [.. anchorIds]);
    }

    internal static async Task<string[]> MemberTokensAsync(
        PegasusDbContext context,
        IReadOnlyList<Guid> receiptIds,
        CancellationToken cancellationToken)
    {
        var whatsapp = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        return await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receiptIds.Contains(receipt.Id) && receipt.SourceChannel == whatsapp)
            .Select(receipt => receipt.ExternalReceiptToken)
            .ToArrayAsync(cancellationToken);
    }

    /// <summary>The chat a member token names through its first message, or null.</summary>
    internal static Guid? ChatOf(IReadOnlyList<ResolvedBurstMessage> resolved, string token) =>
        WhatsAppBurstIntake.TryReadFirstMessageId(token, out var firstMessageId)
            ? resolved.FirstOrDefault(message => message.Id == firstMessageId)?.ChatId
            : null;
}
