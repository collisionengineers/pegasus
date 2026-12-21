using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Image Source of a record's photographs: the chat its messages came
/// from, who sent them, the chat's confirmed contacts with the active
/// Principals behind them, and (when requested) any chat messages within 15
/// minutes before or after one of the burst's photographs
/// (<see cref="ImageIntakeSource.CorrespondenceIntervals"/>) that name a vehicle
/// registration. The messages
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
    public async Task<IReadOnlyList<string>> ReadLinkedRegistrationsAsync(
        string submissionToken, DateTimeOffset identifiedAtUtc, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The claim names the chat before any message gets its receipt id.
        // This is the whole chat, including staff's earlier requests. Only
        // pairing has a Principal, workflow stage or report-sent restriction.
        var linkedCases = (
            from claim in context.Set<WhatsAppBurstClaimEntity>()
            where claim.SubmissionToken == submissionToken && claim.DeclaredCaseId == null && !claim.StaffChosen
            join message in context.Set<RetainedWhatsAppMessageEntity>() on claim.ChatId equals message.ChatId
            join link in context.Set<WhatsAppMessageCaseLinkEntity>() on message.Id equals link.MessageId
            where link.UnlinkedAtUtc == null && link.LinkedAtUtc <= identifiedAtUtc
                && link.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId
            select link.CaseId).Distinct();
        return await LinkedRegistrationsAsync(context, linkedCases, cancellationToken);
    }

    public async Task<ImageIntakeSplitRun?> ReadSplitRunAsync(
        string submissionToken, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var claim = await context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.SubmissionToken == submissionToken
                && item.DeclaredCaseId == null
                && !item.StaffChosen
                && item.TypedRegistration == null)
            .Select(item => new { item.InheritedPlateRegistration, item.RunUnresolved, item.RunKey })
            .FirstOrDefaultAsync(cancellationToken);
        if (claim is null) return null;
        if (claim.RunKey is not { } runKey)
            return claim.InheritedPlateRegistration is not null || claim.RunUnresolved
                ? new ImageIntakeSplitRun(claim.InheritedPlateRegistration, claim.RunUnresolved)
                : null;
        var rows = await (
            from part in context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
            where part.RunKey == runKey
            join member in context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking() on part.FirstMessageId equals member.FirstMessageId
            join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking() on member.MessageId equals message.Id
            where message.RevokedAtUtc == null
            select new { message.Id, message.PreClaimPlateOutcome, message.PreClaimPlateRegistration, message.PreClaimPlateConfidence })
            .ToArrayAsync(cancellationToken);
        var reads = new List<ImageIntakeGroupMemberRecognition>(rows.Length);
        foreach (var row in rows)
        {
            if (!Enum.TryParse<VrmRecognitionOutcomeKind>(row.PreClaimPlateOutcome, out var outcome))
                return new ImageIntakeSplitRun(claim.InheritedPlateRegistration, claim.RunUnresolved);
            reads.Add(new(row.Id, true, outcome, row.PreClaimPlateRegistration, row.PreClaimPlateConfidence));
        }
        return new ImageIntakeSplitRun(claim.InheritedPlateRegistration, claim.RunUnresolved) { RunRecognitions = reads };
    }

    /// <summary>
    /// The confirmed registrations of the unarchived Cases among
    /// <paramref name="linkedCases"/>: the one rule for what a chat's linked
    /// Cases can confirm of an unsure plate read, whether a set's plates are read
    /// before it is claimed or after.
    /// </summary>
    internal static async Task<string[]> LinkedRegistrationsAsync(
        PegasusDbContext context, IQueryable<Guid> linkedCases, CancellationToken cancellationToken)
    {
        // The matching index can include a suggestion. Use the same
        // accepted registration as a photo link, on the current work.
        var currentIds = CaseWorkScope.CurrentWorkIds(context);
        var registrations =
            from work in context.ActiveCaseWorks
            join field in context.CaseDataFields on work.Id equals field.WorkId
            where currentIds.Contains(work.Id) && field.FieldName == CaseDataFieldNames.VehicleRegistration
                && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
            select new { work.CaseId, field.ValueKind, field.Value };
        var rows = await (
            from caseId in linkedCases
            join formal in context.CaseWorkflows on caseId equals formal.CaseId into workflows
            from workflow in workflows.DefaultIfEmpty()
            join other in context.Triage on caseId equals other.CaseId into triages
            from triage in triages.DefaultIfEmpty()
            join registration in registrations on caseId equals registration.CaseId into fields
            from field in fields.DefaultIfEmpty()
            where workflow.ArchivedAtUtc == null
            select new { CaseId = caseId, triage.NormalizedVehicleRegistration, field.ValueKind, field.Value })
            .ToArrayAsync(cancellationToken);
        return rows.GroupBy(row => row.CaseId)
            .Select(group => group.First().NormalizedVehicleRegistration
                ?? EfVehicleWorkflowStore.CurrentRegistration(group.Select(row => (row.ValueKind, row.Value))))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    }

    public async Task<ImageIntakeSource?> ReadAsync(
        IReadOnlyCollection<string> memberTokens,
        CancellationToken cancellationToken,
        bool includeRegistrationMessages = false,
        bool includeMessageCount = false)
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
        var sources = await SourcesAsync(context,
            new Dictionary<Guid, ResolvedBurstMessage[]> { [chatId] = chatBurst }, cancellationToken);
        var source = sources[chatId];
        var registrationMessages = new List<ImageIntakeChatRegistrationMessage>();
        var messageCount = 0;
        var window = includeRegistrationMessages || includeMessageCount
            ? await EfImageSourceResolution.WindowAsync(context, tokens, chatBurst, cancellationToken)
            : null;
        if (includeRegistrationMessages)
        {
            var windowMessages = await window!.Messages(context)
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
            messageCount = windowMessages.Count;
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
                            : source.ChatName);
                registrationMessages.Add(new ImageIntakeChatRegistrationMessage(
                    message.Id,
                    message.TimestampUtc,
                    sender,
                    displayText,
                    registrations));
            }
        }
        else if (window is not null)
        {
            messageCount = await window.Messages(context).CountAsync(cancellationToken);
        }

        return source with { RegistrationMessages = registrationMessages, MessageCount = messageCount };
    }

    /// <summary>
    /// The same live Image Source on a record and on its Case. A Case may
    /// have several records from one chat. Its contacts are shared, while
    /// each record names only the senders of its own burst.
    /// </summary>
    internal static async Task<Dictionary<Guid, ImageIntakeSource>> SourcesAsync(
        PegasusDbContext context,
        IReadOnlyDictionary<Guid, ResolvedBurstMessage[]> bursts,
        CancellationToken cancellationToken)
    {
        var chatIds = bursts.Values.Select(burst => burst[0].ChatId).Distinct().ToArray();
        if (chatIds.Length == 0)
        {
            return [];
        }

        var names = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chatIds.Contains(chat.Id))
            .ToDictionaryAsync(chat => chat.Id, chat => chat.DisplayName, cancellationToken);
        var contacts = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                join organization in context.Organizations.AsNoTracking() on link.OrganizationId equals organization.Id
                where chatIds.Contains(link.ChatId) && link.State == WhatsAppLinkStates.Confirmed
                select new
                {
                    link.ChatId,
                    organization.Id,
                    organization.Name,
                    organization.Role,
                    organization.Address,
                    organization.Postcode
                })
            .ToListAsync(cancellationToken);
        var organizationIds = contacts.Select(contact => contact.Id).Distinct().ToArray();
        var principals = await SuggestedPrincipalsAsync(context, organizationIds, cancellationToken);
        var byChat = contacts.OrderBy(contact => contact.Name, StringComparer.OrdinalIgnoreCase)
            .ToLookup(contact => contact.ChatId, contact => new ImageIntakeSourceContact(
                contact.Id,
                contact.Name,
                EfContactDirectoryAdministration.ParseRole(contact.Role),
                principals.GetValueOrDefault(contact.Id) ?? [],
                EfContactDirectoryAdministration.FullAddress(contact.Address, contact.Postcode)));
        return bursts.ToDictionary(pair => pair.Key, pair =>
        {
            var chatId = pair.Value[0].ChatId;
            var senders = Senders(pair.Value
                .Where(message => !message.FromMe && !message.IsCollisionEngineersSender)
                .Select(message => (message.SenderDisplayName, message.SenderPhoneNormalized)));
            return new ImageIntakeSource(names[chatId], senders, [.. byChat[chatId]]);
        });
    }

    private static async Task<Dictionary<Guid, IReadOnlyList<ImageIntakePrincipal>>> SuggestedPrincipalsAsync(
        PegasusDbContext context, Guid[] organizationIds, CancellationToken cancellationToken)
    {
        if (organizationIds.Length == 0)
        {
            return [];
        }

        // A Principal contact's own Principals and the Principals a Claim
        // Source or Repairer is linked to. Only active ones are suggestions.
        var own = context.Principals.AsNoTracking()
            .Where(principal => principal.IsActive && organizationIds.Contains(principal.OrganizationId))
            .Select(principal => new { principal.OrganizationId, principal.Id, principal.Code });
        var linked =
            from link in context.Set<ContactPrincipalLinkEntity>().AsNoTracking()
            join principal in context.Principals.AsNoTracking() on link.PrincipalId equals principal.Id
            where principal.IsActive && organizationIds.Contains(link.OrganizationId)
            select new { link.OrganizationId, principal.Id, principal.Code };
        return (await own.Concat(linked).ToListAsync(cancellationToken))
            .GroupBy(principal => principal.OrganizationId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<ImageIntakePrincipal>)[.. group
                    .Select(principal => new ImageIntakePrincipal(principal.Id, principal.Code))
                    .DistinctBy(principal => principal.Id)
                    .OrderBy(principal => principal.Code, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// Active confirmed Repairer and Claim Source contacts (with an address)
    /// from the WhatsApp chats whose messages supplied Vehicle images records
    /// that completed a merge into <paramref name="caseId"/>. Every burst
    /// belongs to one chat, so each merged WhatsApp record's origin receipt
    /// resolves its chat through a union of the <c>IntakeReceiptId</c> index
    /// (post-link) and the filtered <c>MediaBurstKey</c> index (pre-link).
    /// The chats are read first, from the Case, and the contacts only when
    /// there is one: as one statement the read was planned from every
    /// confirmed chat link and walked each of those chats' messages on every
    /// Case page, about 17,000 page reads a call on production (#2861). A
    /// Case with no merged WhatsApp record, which is nearly every Case, still
    /// costs one statement.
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
        var chatIds = await chatIdsByReceipt.Union(chatIdsByToken).ToListAsync(cancellationToken);
        if (chatIds.Count == 0)
        {
            return [];
        }

        var contacts = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking()
                join organization in context.Organizations.AsNoTracking()
                    on link.OrganizationId equals organization.Id
                where EF.Parameter(chatIds).Contains(link.ChatId)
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
