using Microsoft.EntityFrameworkCore;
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

    /// <summary>The chat a member token names through its first message, or null.</summary>
    internal static Guid? ChatOf(IReadOnlyList<ResolvedBurstMessage> resolved, string token) =>
        WhatsAppBurstIntake.TryReadFirstMessageId(token, out var firstMessageId)
            ? resolved.FirstOrDefault(message => message.Id == firstMessageId)?.ChatId
            : null;
}
