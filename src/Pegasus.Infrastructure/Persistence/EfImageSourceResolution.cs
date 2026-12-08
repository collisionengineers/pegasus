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
/// The one way a member token names a chat: through a kept message that
/// carries the token as its mark or, for a burst published but not yet marked
/// (or set aside), through the first message the token names by its id, which
/// is kept and unrevoked. A token names nothing when its first message is gone
/// or revoked.
/// </summary>
internal static class EfImageSourceResolution
{
    /// <summary>
    /// The kept messages the <paramref name="tokens"/> name, oldest first.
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

        var firstIds = tokens
            .Select(token => WhatsAppBurstIntake.TryReadFirstMessageId(token, out var id) ? id : (Guid?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        return await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => (message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey))
                || (firstIds.Contains(message.Id) && message.RevokedAtUtc == null))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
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
    }

    /// <summary>The chat a member token names through resolved messages, or null.</summary>
    internal static Guid? ChatOf(IReadOnlyList<ResolvedBurstMessage> resolved, string token) =>
        resolved.FirstOrDefault(message => message.MediaBurstKey == token)?.ChatId
        ?? (WhatsAppBurstIntake.TryReadFirstMessageId(token, out var firstMessageId)
            ? resolved.FirstOrDefault(message => message.Id == firstMessageId)?.ChatId
            : null);
}
