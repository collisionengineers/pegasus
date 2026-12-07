using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Image Source of a record's photographs: the chat its messages came
/// from, who sent them, the chat's confirmed contacts with the active
/// Principals behind them, and any chat messages within the burst's ±15-minute
/// window that name a vehicle registration. The messages are found by the
/// member token each keeps, which the burst settle step writes as soon as the
/// burst is submitted, so the read answers before the message's receipt link is
/// written. Nothing is stored: a chat linked again later changes what an old
/// record shows.
/// </summary>
internal sealed class EfImageIntakeSourceReads(IDbContextFactory<PegasusDbContext> contextFactory)
    : IImageIntakeSourceReads
{
    public async Task<ImageIntakeSource?> ReadAsync(
        IReadOnlyCollection<string> memberTokens,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memberTokens);
        var tokens = memberTokens
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .Select(token => token.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (tokens.Length == 0)
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A burst is one sender's messages in one chat; reading its messages
        // once gives the chat, the senders, and the burst's exact time bounds.
        var burstMessages = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Select(message => new
            {
                message.ChatId,
                message.TimestampUtc,
                message.FromMe,
                message.IsCollisionEngineersSender,
                message.SenderDisplayName,
                message.SenderPhoneNormalized
            })
            .ToListAsync(cancellationToken);
        if (burstMessages.Count == 0)
        {
            return null;
        }

        var chatId = burstMessages[0].ChatId;
        var chatBurst = burstMessages.Where(message => message.ChatId == chatId).ToArray();
        var windowFrom = chatBurst.Min(message => message.TimestampUtc) - ImageIntakeSource.CorrespondenceWindow;
        var windowTo = chatBurst.Max(message => message.TimestampUtc) + ImageIntakeSource.CorrespondenceWindow;
        var chatName = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chat.Id == chatId)
            .Select(chat => chat.DisplayName)
            .SingleAsync(cancellationToken);
        var windowMessages = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.ChatId == chatId
                && message.RevokedAtUtc == null
                && message.TimestampUtc >= windowFrom
                && message.TimestampUtc <= windowTo)
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Select(message => new
            {
                message.Id,
                message.TimestampUtc,
                message.FromMe,
                message.IsCollisionEngineersSender,
                message.SenderDisplayName,
                message.SenderPhoneNormalized,
                message.Body,
                message.Caption,
                message.FileName
            })
            .ToListAsync(cancellationToken);
        var registrationMessages = new List<ImageIntakeChatRegistrationMessage>();
        foreach (var message in windowMessages)
        {
            var extractionText = string.Join('\n', new[] { message.Body, message.Caption, message.FileName }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            var registrations = MessageRegistrationExtractor.Extract(extractionText);
            if (registrations.Count == 0)
            {
                continue;
            }

            var displayText = string.Join(" · ", new[] { message.Body?.Trim(), message.Caption?.Trim() }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            if (string.IsNullOrWhiteSpace(displayText))
            {
                displayText = message.FileName?.Trim() ?? string.Empty;
            }

            var sender = message.FromMe || message.IsCollisionEngineersSender
                ? "Collision Engineers"
                : (message.SenderDisplayName?.Trim() is { Length: > 0 } name
                    ? name
                    : message.SenderPhoneNormalized?.Trim() is { Length: > 0 } phone
                        ? phone
                        : chatName);
            registrationMessages.Add(new ImageIntakeChatRegistrationMessage(
                message.Id,
                message.TimestampUtc,
                sender,
                displayText,
                registrations));
        }

        var contacts = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                join organization in context.Organizations.AsNoTracking() on link.OrganizationId equals organization.Id
                where link.ChatId == chatId && link.State == WhatsAppLinkStates.Confirmed
                select new
                {
                    organization.Id,
                    organization.Name,
                    organization.Role,
                    organization.Address,
                    organization.Postcode
                })
            .ToListAsync(cancellationToken);
        var organizationIds = contacts.Select(contact => contact.Id).Distinct().ToArray();
        var senders = Senders(chatBurst
            .Where(row => !row.FromMe && !row.IsCollisionEngineersSender)
            .Select(row => (row.SenderDisplayName, row.SenderPhoneNormalized)));
        if (organizationIds.Length == 0)
        {
            return new ImageIntakeSource(chatName, senders, [])
            {
                RegistrationMessages = registrationMessages
            };
        }

        // A Principal contact's own Principals (a Principal record stands behind
        // its organisation), and the Principals a Claim Source or Repairer is
        // linked to; only the active ones are a suggestion.
        var own = await context.Principals
            .AsNoTracking()
            .Where(principal => principal.IsActive && organizationIds.Contains(principal.OrganizationId))
            .Select(principal => new { principal.OrganizationId, principal.Id, principal.Code })
            .ToListAsync(cancellationToken);
        var linked = await (
                from link in context.Set<ContactPrincipalLinkEntity>().AsNoTracking()
                join principal in context.Principals.AsNoTracking() on link.PrincipalId equals principal.Id
                where principal.IsActive && organizationIds.Contains(link.OrganizationId)
                select new { link.OrganizationId, principal.Id, principal.Code })
            .ToListAsync(cancellationToken);
        var principals = own
            .Concat(linked)
            .GroupBy(principal => principal.OrganizationId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<ImageIntakePrincipal>)[.. group
                    .Select(principal => new ImageIntakePrincipal(principal.Id, principal.Code))
                    .DistinctBy(principal => principal.Id)
                    .OrderBy(principal => principal.Code, StringComparer.OrdinalIgnoreCase)]);
        return new ImageIntakeSource(
            chatName,
            senders,
            [.. contacts
                .OrderBy(contact => contact.Name, StringComparer.OrdinalIgnoreCase)
                .Select(contact => new ImageIntakeSourceContact(
                    contact.Id,
                    contact.Name,
                    EfContactDirectoryAdministration.ParseRole(contact.Role),
                    principals.GetValueOrDefault(contact.Id) ?? [],
                    EfContactDirectoryAdministration.FullAddress(contact.Address, contact.Postcode)))])
        {
            RegistrationMessages = registrationMessages
        };
    }

    /// <summary>
    /// Active confirmed Repairer and Claim Source contacts (with an address)
    /// from the WhatsApp chats whose messages supplied the given merged image
    /// receipts, reusing the same token-to-chat and confirmed-contact lookup.
    /// </summary>
    internal static async Task<IReadOnlyList<ImageSourceInspectionAddress>> ReadConfirmedAddressesForMergedReceiptsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> receiptIds,
        IReadOnlyCollection<string> memberTokens,
        CancellationToken cancellationToken)
    {
        var ids = receiptIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        var tokens = memberTokens
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .Select(token => token.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0 && tokens.Length == 0)
        {
            return [];
        }

        var chatIds = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message =>
                (tokens.Length > 0 && message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey))
                || (ids.Length > 0 && message.IntakeReceiptId != null && ids.Contains(message.IntakeReceiptId.Value)))
            .Select(message => message.ChatId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        if (chatIds.Length == 0)
        {
            return [];
        }

        var contacts = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                join organization in context.Organizations.AsNoTracking() on link.OrganizationId equals organization.Id
                where chatIds.Contains(link.ChatId)
                    && link.State == WhatsAppLinkStates.Confirmed
                    && organization.Active
                    && (organization.Role == "repairer" || organization.Role == "claim_source")
                select new
                {
                    organization.Id,
                    organization.Name,
                    organization.Role,
                    organization.Address,
                    organization.Postcode
                })
            .ToListAsync(cancellationToken);
        return [.. contacts
            .Select(contact => new
            {
                contact.Id,
                contact.Name,
                Role = EfContactDirectoryAdministration.ParseRole(contact.Role),
                Address = EfContactDirectoryAdministration.FullAddress(contact.Address, contact.Postcode)
            })
            .Where(contact => !string.IsNullOrWhiteSpace(contact.Address))
            .DistinctBy(contact => contact.Id)
            .OrderBy(contact => contact.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(contact => contact.Id)
            .Select(contact => new ImageSourceInspectionAddress(
                contact.Id,
                contact.Name,
                contact.Role,
                contact.Address!))];
    }

    /// <summary>Who sent the photographs, each once, by name or else by number.</summary>
    private static IReadOnlyList<string> Senders(IEnumerable<(string? Name, string? Phone)> sent) =>
        [.. sent
            .Select(sender => (sender.Name ?? sender.Phone)?.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];
}
