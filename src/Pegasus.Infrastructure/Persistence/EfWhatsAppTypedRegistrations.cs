using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The vehicle registrations the senders of a chat's pictures typed, read from
/// the live words of their messages: body, caption and file name, never a
/// quoted reply's, and never a token that is a Case's reference or a claim
/// reference. The stored fresh-registration list is not used, because an edit
/// can leave it stale or absent. <see cref="WhatsAppVehicleGrouping"/> decides
/// which picture each one is for.
/// </summary>
internal static class EfWhatsAppTypedRegistrations
{
    /// <summary>The key one sender is known by in a chat, as pictures are grouped.</summary>
    internal static string SenderKey(bool isGroup, string? authorJid, Guid messageId) =>
        isGroup && authorJid is null
            ? "message:" + messageId.ToString("N")
            : "author:" + authorJid;

    internal static async Task<List<WhatsAppTypedMessage>> ReadAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> chatIds,
        DateTimeOffset firstPictureUtc,
        DateTimeOffset lastPictureUtc,
        CancellationToken cancellationToken)
    {
        var windowStart = firstPictureUtc - WhatsAppVehicleGrouping.TypedWindow;
        var windowEnd = lastPictureUtc + WhatsAppVehicleGrouping.TypedWindow;
        var ids = chatIds.ToArray();
        var rows = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join chat in context.Set<WhatsAppChatEntity>() on message.ChatId equals chat.Id
                where ids.Contains(message.ChatId)
                    && !message.FromMe
                    && !message.IsCollisionEngineersSender
                    && message.RevokedAtUtc == null
                    && message.TimestampUtc >= windowStart
                    && message.TimestampUtc <= windowEnd
                    && (message.Body != null || message.Caption != null || message.FileName != null)
                select new
                {
                    message.Id,
                    message.ChatId,
                    chat.IsGroup,
                    message.AuthorJid,
                    message.TimestampUtc,
                    message.Body,
                    message.Caption,
                    message.FileName
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        // A token that is a Case's reference or a claim reference is never a
        // plate, however it is shaped (the message association's own rule).
        var claimTokens = rows.ToDictionary(
            row => row.Id, row => MailClaimReferenceTokens.Extract(row.Body, row.Caption, row.FileName));
        var allTokens = claimTokens.Values.SelectMany(tokens => tokens).Distinct(StringComparer.Ordinal).ToArray();
        var (_, matchedClaims) = await EfIntakeMutationStore.ClaimReferenceCaseIdsAsync(
            context, allTokens, cancellationToken);
        var references = allTokens.Length == 0
            ? []
            : await context.Cases
                .AsNoTracking()
                .Where(item => allTokens.Contains(item.Reference)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => item.Reference)
                .ToListAsync(cancellationToken);
        var referenceTokens = matchedClaims.Concat(references).ToHashSet(StringComparer.Ordinal);

        var typed = new List<WhatsAppTypedMessage>();
        foreach (var row in rows)
        {
            var text = string.Join('\n', new[] { row.Body, row.Caption, row.FileName }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            var registrations = MessageRegistrationExtractor.Extract(
                text, claimTokens[row.Id].Where(referenceTokens.Contains));
            if (registrations.Count > 0)
            {
                typed.Add(new(row.ChatId, SenderKey(row.IsGroup, row.AuthorJid, row.Id), row.TimestampUtc, registrations)
                {
                    MessageId = row.Id
                });
            }
        }

        return typed;
    }
}
