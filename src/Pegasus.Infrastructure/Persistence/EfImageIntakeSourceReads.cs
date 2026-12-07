using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Image Source of a record's photographs: the chat its messages came
/// from, who sent them, and the chat's confirmed contacts with the active
/// Principals behind them. The messages are found by the member token each
/// keeps, which the burst settle step writes as soon as the burst is
/// submitted, so the read answers before the message's receipt link is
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
        // A burst is one sender's messages in one chat, so one message of it
        // names the chat for them all.
        var chatId = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.MediaBurstKey != null && tokens.Contains(message.MediaBurstKey))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Select(message => (Guid?)message.ChatId)
            .FirstOrDefaultAsync(cancellationToken);
        if (chatId is null)
        {
            return null;
        }

        var sent = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.ChatId == chatId
                && message.MediaBurstKey != null
                && tokens.Contains(message.MediaBurstKey)
                && !message.FromMe
                && !message.IsCollisionEngineersSender)
            .Select(message => new { message.SenderDisplayName, message.SenderPhoneNormalized })
            .ToListAsync(cancellationToken);
        var chatName = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chat.Id == chatId)
            .Select(chat => chat.DisplayName)
            .SingleAsync(cancellationToken);
        var contacts = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                join organization in context.Organizations.AsNoTracking() on link.OrganizationId equals organization.Id
                where link.ChatId == chatId && link.State == WhatsAppLinkStates.Confirmed
                select new { organization.Id, organization.Name, organization.Role })
            .ToListAsync(cancellationToken);
        var organizationIds = contacts.Select(contact => contact.Id).Distinct().ToArray();
        var senders = Senders(sent.Select(row => (row.SenderDisplayName, row.SenderPhoneNormalized)));
        if (organizationIds.Length == 0)
        {
            return new ImageIntakeSource(chatName, senders, []);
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
                    principals.GetValueOrDefault(contact.Id) ?? []))]);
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
