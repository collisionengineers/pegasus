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
internal sealed record IntakeChatWindow(Guid ChatId, DateTimeOffset From, DateTimeOffset Through, HashSet<Guid> Members)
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

        var anchors = rows.Where(message => message.RevokedAtUtc is null).ToDictionary(message => message.Id);
        var first = firstIds.ToHashSet();
        return [.. rows
            .Where(message => message.RevokedAtUtc is null
                && (first.Contains(message.Id)
                    || (message.MediaBurstKey is { } key
                        && WhatsAppBurstIntake.TryReadFirstMessageId(key, out var id)
                        && anchors.TryGetValue(id, out var anchor)
                        && message.ChatId == anchor.ChatId)))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)];
    }

    /// <summary>Resolve record sources together without letting one burst supply another's anchor.</summary>
    internal static async Task<Dictionary<Guid, ResolvedBurstMessage[]>> BurstsAsync(
        PegasusDbContext context,
        IReadOnlyDictionary<Guid, string[]> byRecord,
        CancellationToken cancellationToken)
    {
        var all = byRecord.Values.SelectMany(tokens => tokens).Distinct(StringComparer.Ordinal).ToArray();
        var resolved = await ResolveAsync(context, all, cancellationToken);
        var result = new Dictionary<Guid, ResolvedBurstMessage[]>();
        foreach (var (id, tokens) in byRecord)
        {
            var anchors = tokens.Select(token =>
                WhatsAppBurstIntake.TryReadFirstMessageId(token, out var first) ? first : Guid.Empty).ToHashSet();
            var burst = resolved.Where(message => anchors.Contains(message.Id)
                || (message.MediaBurstKey is { } key && tokens.Contains(key, StringComparer.Ordinal))).ToArray();
            if (burst.Length > 0)
            {
                result.Add(id, burst.Where(message => message.ChatId == burst[0].ChatId).ToArray());
            }
        }
        return result;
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
        var missing = MissingTokens(tokens, chatBurst);
        var times = await ReceiptTimesAsync(context, missing, cancellationToken);
        return Window(chatBurst, times.Values);
    }

    internal static async Task<Dictionary<Guid, IntakeChatWindow>> WindowsAsync(
        PegasusDbContext context,
        IReadOnlyDictionary<Guid, string[]> byRecord,
        CancellationToken cancellationToken)
    {
        var bursts = await BurstsAsync(context, byRecord, cancellationToken);
        var missing = bursts.ToDictionary(pair => pair.Key, pair => MissingTokens(byRecord[pair.Key], pair.Value));
        var times = await ReceiptTimesAsync(context, missing.Values.SelectMany(keys => keys).Distinct().ToArray(),
            cancellationToken);
        return bursts.ToDictionary(pair => pair.Key, pair => Window(pair.Value,
            missing[pair.Key].Where(times.ContainsKey).Select(key => times[key])));
    }

    // A burst published before all of its messages are marked still spans
    // the actual image times. Only the anchored burst's own receipts count.
    private static string[] MissingTokens(IReadOnlyCollection<string> tokens, ResolvedBurstMessage[] chatBurst)
    {
        var marked = chatBurst.Select(message => message.MediaBurstKey).ToHashSet(StringComparer.Ordinal);
        var members = chatBurst.Select(message => message.Id).ToHashSet();
        return tokens.Where(token => !marked.Contains(token)
            && WhatsAppBurstIntake.TryReadFirstMessageId(token, out var first)
            && members.Contains(first)
            && !string.Equals(token, WhatsAppBurstIntake.GroupToken(first), StringComparison.Ordinal)).ToArray();
    }

    private static async Task<Dictionary<string, DateTimeOffset>> ReceiptTimesAsync(
        PegasusDbContext context, string[] missing, CancellationToken cancellationToken)
    {
        if (missing.Length == 0)
        {
            return [];
        }
        var whatsapp = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        return await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receipt.SourceChannel == whatsapp && missing.Contains(receipt.ExternalReceiptToken))
            .ToDictionaryAsync(receipt => receipt.ExternalReceiptToken, receipt => receipt.ReceivedAtUtc, cancellationToken);
    }

    private static IntakeChatWindow Window(ResolvedBurstMessage[] chatBurst, IEnumerable<DateTimeOffset> receiptTimes)
    {
        var times = chatBurst.Select(message => message.TimestampUtc).Concat(receiptTimes).ToArray();
        return new(chatBurst[0].ChatId,
            times.Min() - ImageIntakeSource.CorrespondenceWindow,
            times.Max() + ImageIntakeSource.CorrespondenceWindow,
            chatBurst.Select(message => message.Id).ToHashSet());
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
