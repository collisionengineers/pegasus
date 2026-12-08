using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Image Source of a record's photographs: the chat its messages came
/// from, who sent them, the chat's confirmed contacts with the active
/// Principals behind them, and (when requested) any chat messages within the
/// burst's ±15-minute window that name a vehicle registration. The messages
/// are found by the member token each keeps as its mark or, for a burst
/// published but not yet marked, through the first message the token names
/// (<see cref="EfImageSourceResolution"/>), so the read answers before the
/// message's receipt link is written and whatever the running sweep has done.
/// Nothing is stored: a chat linked again later changes what an old record
/// shows.
/// </summary>
internal sealed class EfImageIntakeSourceReads(IDbContextFactory<PegasusDbContext> contextFactory)
    : IImageIntakeSourceReads
{
    public async Task<ImageIntakeSource?> ReadAsync(
        IReadOnlyCollection<string> memberTokens,
        CancellationToken cancellationToken,
        bool includeRegistrationMessages = false)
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
        // names the chat for them all. The token names its messages through their
        // mark or, for a burst published but not yet marked, through the first
        // message it names by its id (EfImageSourceResolution).
        var resolved = await EfImageSourceResolution.ResolveAsync(context, tokens, cancellationToken);
        if (resolved.Count == 0)
        {
            return null;
        }

        var chatId = resolved[0].ChatId;
        var chatBurst = resolved.Where(message => message.ChatId == chatId).ToArray();
        var chatName = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chat.Id == chatId)
            .Select(chat => chat.DisplayName)
            .SingleAsync(cancellationToken);
        var registrationMessages = new List<ImageIntakeChatRegistrationMessage>();
        if (includeRegistrationMessages)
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
            .Where(message => !message.FromMe && !message.IsCollisionEngineersSender)
            .Select(message => (message.SenderDisplayName, message.SenderPhoneNormalized)));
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
    /// from the WhatsApp chats whose messages supplied Vehicle images records
    /// that completed a merge into <paramref name="caseId"/>. Runs as a single
    /// SQL query: every burst belongs to one chat, so each merged WhatsApp
    /// record's origin receipt resolves its chat through a union of the
    /// <c>IntakeReceiptId</c> index (post-link) and the filtered
    /// <c>MediaBurstKey</c> index (pre-link).
    /// </summary>
    internal static async Task<IReadOnlyList<ImageSourceInspectionAddress>> ReadConfirmedAddressesForMergedCaseAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var mergedState = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase);
        var mergedIntakes = context.ImageIntakes
            .AsNoTracking()
            .Where(item => item.LifecycleState == mergedState
                && item.MergedIntoCaseId == caseId
                && item.SourceChannel == "whatsapp");
        var chatIdsByReceipt =
            from intake in mergedIntakes
            join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                on (Guid?)intake.OriginReceiptId equals message.IntakeReceiptId
            select message.ChatId;
        var chatIdsByToken =
            from intake in mergedIntakes
            join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                on intake.ExternalReceiptToken equals message.MediaBurstKey
            where message.IntakeReceiptId == null
            select message.ChatId;
        var chatIds = chatIdsByReceipt.Union(chatIdsByToken);

        var contacts = await (
                from chatId in chatIds
                join link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                    on chatId equals link.ChatId
                join organization in context.Organizations.AsNoTracking()
                    on link.OrganizationId equals organization.Id
                where link.State == WhatsAppLinkStates.Confirmed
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
            .Distinct()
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
