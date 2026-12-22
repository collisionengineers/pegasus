using System.Text.Json;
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
    bool FromMe,
    bool IsCollisionEngineersSender,
    string? SenderDisplayName,
    string? SenderPhoneNormalized);

/// <summary>
/// The retained, unrevoked chat the record shows: its chat within the
/// correspondence intervals of the record's photographs
/// (<see cref="ImageIntakeSource.CorrespondenceIntervals"/>). A triage mark is
/// immaterial.
/// </summary>
internal sealed record IntakeChatWindow(
    Guid ChatId, IReadOnlyList<ImageIntakeChatInterval> Intervals, HashSet<Guid> Members,
    (Guid Id, DateTimeOffset Sent)[] DefiningMessages)
{
    public bool Contains(Guid chatId, DateTimeOffset sent) =>
        chatId == ChatId && Intervals.Any(interval => sent >= interval.From && sent <= interval.Through);

    // The intervals go in as one JSON parameter, so a set of photographs far
    // apart cannot reach the parameter limit, and each interval seeks its own
    // stretch of the chat on (ChatId, TimestampUtc): the time between two
    // far-apart photographs is not read.
    public IQueryable<RetainedWhatsAppMessageEntity> Messages(PegasusDbContext context)
    {
        var intervals = JsonSerializer.Serialize(Intervals);
        return context.Set<RetainedWhatsAppMessageEntity>().FromSqlInterpolated($"""
            SELECT [m].*
            FROM OPENJSON({intervals}) WITH (
                [From] datetimeoffset '$.From',
                [Through] datetimeoffset '$.Through') AS [i]
            CROSS APPLY (
                SELECT [r].*
                FROM [RetainedWhatsAppMessages] AS [r] WITH (FORCESEEK)
                WHERE [r].[ChatId] = {ChatId} AND [r].[RevokedAtUtc] IS NULL
                    AND [r].[TimestampUtc] >= [i].[From] AND [r].[TimestampUtc] <= [i].[Through]) AS [m]
            """).AsNoTracking();
    }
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

        // The burst-key index only covers unfiled messages. Start at the
        // token's primary keys, then seek within their chats. Never scan the
        // retained table for a key that has no live anchor.
        var firstIds = FirstMessageIds(tokens).ToArray();
        if (firstIds.Length == 0)
        {
            return [];
        }
        var messages = context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .Where(message => message.RevokedAtUtc == null);
        var anchors = await Project(messages.Where(message => firstIds.Contains(message.Id)))
            .ToDictionaryAsync(message => message.Id, cancellationToken);
        if (anchors.Count == 0)
        {
            return [];
        }

        var chats = anchors.Values.Select(message => message.ChatId).Distinct().ToArray();
        var siblings = await Project(messages.Where(message => chats.Contains(message.ChatId)
                && message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey)))
            .ToArrayAsync(cancellationToken);
        return [.. anchors.Values
            .Concat(siblings.Where(message => !anchors.ContainsKey(message.Id)
                && message.MediaBurstKey is { } key
                && WhatsAppBurstIntake.TryReadFirstMessageId(key, out var id)
                && anchors.TryGetValue(id, out var anchor)
                && message.ChatId == anchor.ChatId))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)];

        static IQueryable<ResolvedBurstMessage> Project(IQueryable<RetainedWhatsAppMessageEntity> source) =>
            source.Select(message => new ResolvedBurstMessage(
                message.Id,
                message.MediaBurstKey,
                message.ChatId,
                message.TimestampUtc,
                message.FromMe,
                message.IsCollisionEngineersSender,
                message.SenderDisplayName,
                message.SenderPhoneNormalized));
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
        var pending = await PendingMembersAsync(context, missing, cancellationToken);
        return Window(tokens, chatBurst, pending.Values);
    }

    internal static async Task<Dictionary<Guid, IntakeChatWindow>> WindowsAsync(
        PegasusDbContext context,
        IReadOnlyDictionary<Guid, string[]> byRecord,
        CancellationToken cancellationToken)
    {
        var bursts = await BurstsAsync(context, byRecord, cancellationToken);
        var missing = bursts.ToDictionary(pair => pair.Key, pair => MissingTokens(byRecord[pair.Key], pair.Value));
        var pending = await PendingMembersAsync(context, missing.Values.SelectMany(keys => keys).Distinct().ToArray(),
            cancellationToken);
        return bursts.ToDictionary(pair => pair.Key, pair => Window(byRecord[pair.Key], pair.Value,
            missing[pair.Key].Where(pending.ContainsKey).Select(key => pending[key])));
    }

    // A burst published before all of its messages are marked still takes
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

    private sealed record PendingMember(DateTimeOffset Sent, Guid? MessageId);

    // Publication can finish before the mark and receipt link. The frozen
    // allocation still identifies the photograph for its link reason.
    private static async Task<Dictionary<string, PendingMember>> PendingMembersAsync(
        PegasusDbContext context, string[] missing, CancellationToken cancellationToken)
    {
        if (missing.Length == 0)
        {
            return [];
        }
        var whatsapp = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        return await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receipt.SourceChannel == whatsapp && missing.Contains(receipt.ExternalReceiptToken))
            .Select(receipt => new
            {
                receipt.ExternalReceiptToken,
                receipt.ReceivedAtUtc,
                MessageId = context.Set<WhatsAppBurstClaimMemberEntity>()
                    .Where(member => member.MemberToken == EF.Functions.Collate(
                        receipt.ExternalReceiptToken, PegasusDbContext.BinaryCollation))
                    .Select(member => (Guid?)member.MessageId)
                    .FirstOrDefault()
            })
            .ToDictionaryAsync(row => row.ExternalReceiptToken,
                row => new PendingMember(row.ReceivedAtUtc, row.MessageId), cancellationToken);
    }

    private static IEnumerable<Guid> FirstMessageIds(IEnumerable<string> tokens) =>
        tokens.Select(token => WhatsAppBurstIntake.TryReadFirstMessageId(token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct();

    private static IntakeChatWindow Window(
        IReadOnlyCollection<string> tokens, ResolvedBurstMessage[] chatBurst, IEnumerable<PendingMember> pending)
    {
        // Every retained member establishes the chat and one stretch of it. The
        // first message only names the chat for a record that does not hold its
        // picture: a split put that picture on another record, whose Case it
        // goes to. A pending receipt's time is already fixed by its own
        // allocation.
        var held = chatBurst.Where(message =>
            (message.MediaBurstKey is { } key && tokens.Contains(key, StringComparer.Ordinal))
            || tokens.Contains(WhatsAppBurstIntake.GroupToken(message.Id), StringComparer.Ordinal)).ToArray();
        // Each is kept with the time its stretch was taken from, so a merge
        // can tell that a reader has since corrected a photograph's time.
        var defining = held.Select(message => (message.Id, Sent: message.TimestampUtc)).ToArray();
        var members = defining.Select(item => item.Id).ToHashSet();
        var sent = held.Select(message => message.TimestampUtc).ToList();
        foreach (var member in pending)
        {
            sent.Add(member.Sent);
            if (member.MessageId is { } id)
            {
                members.Add(id);
            }
        }
        if (sent.Count == 0)
        {
            sent.Add(chatBurst[0].TimestampUtc);
        }
        return new(chatBurst[0].ChatId, ImageIntakeSource.CorrespondenceIntervals(sent), members, defining);
    }

    internal static async Task<Dictionary<Guid, string>> TokensByReceiptAsync(
        PegasusDbContext context, Guid[] receiptIds, CancellationToken cancellationToken)
    {
        if (receiptIds.Length == 0)
        {
            return [];
        }
        var whatsapp = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        return await context.IntakeReceipts.AsNoTracking()
            .Where(receipt => receiptIds.Contains(receipt.Id) && receipt.SourceChannel == whatsapp)
            .ToDictionaryAsync(receipt => receipt.Id, receipt => receipt.ExternalReceiptToken, cancellationToken);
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
