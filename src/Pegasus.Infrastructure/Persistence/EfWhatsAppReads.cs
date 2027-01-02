using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What the Case page and the WhatsApp page read of the retained messages.
/// Every read is one page of at most 100 messages, newest first, and one
/// more read for the Case chips of that page; the landing page reads the
/// messages of its listed sets at once. Kept pictures without a direct filing
/// share one custody lookup across the page.
/// </summary>
internal sealed class EfWhatsAppReads(IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppReads
{
    public async Task<WhatsAppCaseTarget?> FindCaseByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Cases.AsNoTracking().Where(item => item.Reference == reference)
            .Select(item => new WhatsAppCaseTarget(item.Id, item.Reference))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WhatsAppActionTarget>> ReadActionTargetsAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0) return [];
        var ids = messageIds.Distinct().ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .Where(message => ids.Contains(message.Id))
            .Select(message => new WhatsAppActionTarget(message.Id, message.ChatId))
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .CountAsync(link => link.CaseId == caseId && link.UnlinkedAtUtc == null, cancellationToken);
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
        Guid caseId,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linked = context.Set<WhatsAppMessageCaseLinkEntity>()
            .Where(link => link.CaseId == caseId && link.UnlinkedAtUtc == null)
            .Select(link => link.MessageId);
        return await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => linked.Contains(message.Id)),
            page,
            cancellationToken);
    }

    private static readonly (string FieldName, string Role)[] CaseContactFields =
    [
        (CaseDataFieldNames.ClaimSourceId, "claim_source"),
        (CaseDataFieldNames.RepairerId, "repairer")
    ];

    public async Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principal = await (
                from kase in context.Cases
                join principalRecord in context.Principals on kase.PrincipalId equals principalRecord.Id
                join organization in context.Organizations on principalRecord.OrganizationId equals organization.Id
                where kase.Id == caseId
                select new { organization.Id, organization.Name })
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (principal is null)
        {
            return [];
        }

        var contacts = new List<WhatsAppCaseContact> { new(principal.Id, principal.Name, "principal") };
        var workIds = CaseWorkScope.SelectedIds(context, caseId, CaseWorkSelector.Current);
        var fields = await context.CaseDataFields
            .AsNoTracking()
            .Where(field => workIds.Contains(field.WorkId)
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.FieldName == CaseDataFieldNames.RepairerId))
            .ToListAsync(cancellationToken);
        foreach (var (fieldName, role) in CaseContactFields)
        {
            if (CaseDataFieldValues.Accepted(fields, fieldName) is { } value
                && Guid.TryParseExact(value, "D", out var organizationId))
            {
                var name = await context.Organizations
                    .AsNoTracking()
                    .Where(organization => organization.Id == organizationId)
                    .Select(organization => organization.Name)
                    .SingleOrDefaultAsync(cancellationToken);
                if (name is not null)
                {
                    contacts.Add(new(organizationId, name, role));
                }
            }
        }

        var ids = contacts.Select(contact => contact.OrganizationId).ToList();
        var confirmed = await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Where(link => ids.Contains(link.OrganizationId) && link.State == WhatsAppLinkStates.Confirmed)
            .Select(link => link.OrganizationId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return [.. contacts.Where(contact => confirmed.Contains(contact.OrganizationId))];
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppContactFeedFilter filter,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chats = context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.OrganizationId == organizationId && link.State == WhatsAppLinkStates.Confirmed)
            .Select(link => link.ChatId);
        var messages = context.Set<RetainedWhatsAppMessageEntity>().Where(message => chats.Contains(message.ChatId));
        if (filter.SinceUtc is { } since)
        {
            messages = messages.Where(message => message.TimestampUtc >= since);
        }

        if (filter.Text is { } text)
        {
            // A registration is read without its spaces and hyphens on both sides.
            var compact = text.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);
            messages = messages.Where(message =>
                (message.Body != null && message.Body.Contains(text))
                || (message.Caption != null && message.Caption.Contains(text))
                || (message.FileName != null && message.FileName.Contains(text))
                || (compact != ""
                    && message.FreshRegistrationsJson != null
                    && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(compact))
                || (compact != ""
                    && message.QuotedRegistrationsJson != null
                    && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(compact)));
        }

        if (filter.Registration is { } registration)
        {
            // The registration is read without its spaces and hyphens,
            // against what the message's text named and what it quoted; the column's collation ignores case.
            var plate = registration.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .ToUpperInvariant();
            messages = messages.Where(message =>
                plate != ""
                && ((message.FreshRegistrationsJson != null
                        && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))
                    || (message.QuotedRegistrationsJson != null
                        && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))));
        }

        if (filter.NotOnCaseId is { } notOnCase)
        {
            messages = messages.Where(message => !context.Set<WhatsAppMessageCaseLinkEntity>().Any(
                link => link.MessageId == message.Id && link.CaseId == notOnCase && link.UnlinkedAtUtc == null));
        }

        return await PageAsync(context, messages, page, cancellationToken);
    }

    public async Task<WhatsAppPageDetails> ReadPageDetailsAsync(
        IReadOnlyList<WhatsAppMessageRow> page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (page.Count == 0)
        {
            return new WhatsAppPageDetails(
                new Dictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>>(),
                new Dictionary<Guid, IReadOnlyList<WhatsAppContactChip>>());
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // One statement each, whatever the page holds: receipts exist only for
        // the messages the office account sent, so every message is asked for.
        var receipts = await ReceiptsAsync(
            context, page.Select(row => row.MessageId).ToList(), cancellationToken);
        var contacts = await ContactChipsAsync(
            context, [.. page.Select(row => row.ChatId).Distinct()], true, cancellationToken);
        return new WhatsAppPageDetails(
            receipts,
            contacts.ToDictionary(group => group.Key, group => (IReadOnlyList<WhatsAppContactChip>)group.ToList()));
    }

    public async Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId
                && message.RevokedAtUtc == null
                && message.StagedBlobKey != null)
            .Select(message => new { message.StagedBlobKey, message.MimeType, message.FileName })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : new(row.StagedBlobKey!, row.MimeType, row.FileName);
    }

    public async Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId && message.RevokedAtUtc == null)
            .Select(message => message.Thumbnail)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<WhatsAppChatPage> ListChatsAsync(
        WhatsAppChatQuery query,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var chats = await FilterChatsAsync(context, query, cancellationToken);

        var total = await chats.CountAsync(cancellationToken);
        var rows = await chats
            .OrderByDescending(chat => chat.LastActivityUtc)
            .ThenBy(chat => chat.Id)
            .Skip(query.Skip)
            .Take(query.Take)
            .Select(chat => new
            {
                chat.Id,
                chat.DisplayName,
                chat.IsGroup,
                chat.MemberCount,
                chat.LastActivityUtc,
                chat.UnreadCount,
                MessageCount = messages.Count(message => message.ChatId == chat.Id),
                NeedsCaseCount = messages.Count(message => message.ChatId == chat.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id)),
                // The last message as three single-value subqueries: each seeks
                // the chat's messages by the index on chat, time and id and keeps
                // the newest by a top-1 sort of that chat alone (the index ends in
                // id ascending, the order in id descending), where one projection
                // of the three ranked every retained message of each listed chat.
                // The order is total, so all three name the same message.
                LastAtUtc = messages
                    .Where(message => message.ChatId == chat.Id)
                    .OrderByDescending(message => message.TimestampUtc)
                    .ThenByDescending(message => message.Id)
                    .Select(message => (DateTimeOffset?)message.TimestampUtc)
                    .FirstOrDefault(),
                LastFromMe = messages
                    .Where(message => message.ChatId == chat.Id)
                    .OrderByDescending(message => message.TimestampUtc)
                    .ThenByDescending(message => message.Id)
                    .Select(message => (bool?)message.FromMe)
                    .FirstOrDefault(),
                LastText = messages
                    .Where(message => message.ChatId == chat.Id)
                    .OrderByDescending(message => message.TimestampUtc)
                    .ThenByDescending(message => message.Id)
                    .Select(message => message.Body ?? message.Caption ?? message.FileName)
                    .FirstOrDefault()
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return new([], total);
        }

        var contacts = await ContactChipsAsync(context, [.. rows.Select(row => row.Id)], false, cancellationToken);
        return new(
        [
            .. rows.Select(row => new WhatsAppChatRow(
                row.Id,
                row.DisplayName,
                row.IsGroup,
                row.MemberCount,
                row.LastActivityUtc,
                row.UnreadCount,
                row.MessageCount,
                row.NeedsCaseCount,
                Clip(row.LastText),
                row.LastFromMe,
                row.LastAtUtc,
                contacts[row.Id].ToList()))
        ], total);
    }

    public async Task<int> CountChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chats = await FilterChatsAsync(context, query, cancellationToken);
        return await chats.CountAsync(cancellationToken);
    }

    public async Task<WhatsAppSuggestedLinkPage> ListSuggestedLinksAsync(
        WhatsAppChatQuery query,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The inner join to Suggested links already restricts to chats with a suggestion,
        // so apply Contact, Category and Search filters once without a duplicate EXISTS.
        var chats = await FilterChatsAsync(context, query with { Scope = WhatsAppChatScope.All }, cancellationToken);
        var contactLinks = context.Set<WhatsAppChatContactLinkEntity>();
        var organizations = context.Set<OrganizationEntity>();
        var suggestions =
            from link in contactLinks
            join chat in chats on link.ChatId equals chat.Id
            join organization in organizations on link.OrganizationId equals organization.Id
            where link.State == WhatsAppLinkStates.Suggested
            select new { Link = link, Chat = chat, Organization = organization };

        var total = await suggestions.CountAsync(cancellationToken);
        if (total == 0)
        {
            return new([], 0);
        }

        // Order matches WhatsAppLinkEvidence.ViewRank: phone, shared_members, verified_business_name/name,
        // then audit (contact_details/mail, messages, name_only/other), then chat name, contact name and link id.
        var rows = await suggestions
            .OrderBy(item =>
                item.Link.EvidenceKind == WhatsAppLinkEvidence.Phone ? 0
                : item.Link.EvidenceKind == WhatsAppLinkEvidence.SharedMembers ? 1
                : item.Link.EvidenceKind == WhatsAppLinkEvidence.VerifiedBusinessName
                    || item.Link.EvidenceKind == WhatsAppLinkEvidence.Name ? 2
                : item.Link.EvidenceKind == WhatsAppLinkEvidence.Audit
                    ? (item.Link.EvidenceSummary == "audit=contact_details" || item.Link.EvidenceSummary == "audit=mail" ? 3
                        : item.Link.EvidenceSummary == "audit=messages" ? 4
                        : 5)
                : 6)
            .ThenBy(item => item.Chat.DisplayName)
            .ThenBy(item => item.Organization.Name)
            .ThenBy(item => item.Link.Id)
            .Skip(query.Skip)
            .Take(query.Take)
            .Select(item => new WhatsAppSuggestedLinkRow(
                item.Link.Id,
                item.Chat.Id,
                item.Chat.DisplayName,
                item.Chat.IsGroup,
                item.Organization.Id,
                item.Organization.Name,
                item.Organization.Role,
                item.Link.EvidenceKind,
                item.Link.EvidenceSummary,
                item.Link.Version,
                contactLinks.Any(confirmed =>
                    confirmed.ChatId == item.Link.ChatId
                    && confirmed.OrganizationId != item.Link.OrganizationId
                    && confirmed.State == WhatsAppLinkStates.Confirmed
                    && organizations.Any(org => org.Id == confirmed.OrganizationId && org.Role == item.Organization.Role))))
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return new(rows, total);
    }

    public async Task<WhatsAppOverview> ReadOverviewAsync(
        DateTimeOffset todayStartUtc,
        DateTimeOffset periodStartUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var shown = ShownByDefault(context.Set<WhatsAppChatEntity>());
        if (!await shown.AnyAsync(cancellationToken))
        {
            return WhatsAppOverview.NoChats;
        }

        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        // From the chats to their messages since the period began, the order of
        // the index on chat and time. Pictures by WhatsAppContentTypes.IsPicture.
        var pictures =
            from chat in shown
            join message in messages on chat.Id equals message.ChatId
            where message.TimestampUtc >= periodStartUtc
                && message.RevokedAtUtc == null
                && !message.FromMe
                && !message.IsCollisionEngineersSender
                && message.MessageType != "sticker"
                && (message.MessageType == WhatsAppContentTypes.Image
                    || (message.MimeType != null && message.MimeType.StartsWith("image/")))
            select message;
        var linked =
            from link in context.Set<WhatsAppMessageCaseLinkEntity>()
            join message in messages on link.MessageId equals message.Id
            join chat in shown on message.ChatId equals chat.Id
            where link.UnlinkedAtUtc == null && link.LinkedAtUtc >= periodStartUtc
            select new { link.MessageId, message.ChatId, link.CaseId, link.LinkedAtUtc, message.TimestampUtc };

        var picturesReceived = await FigureAsync(
            pictures.Select(message => message.TimestampUtc), todayStartUtc, cancellationToken);
        // A message linked to two Cases counts once.
        var messagesLinked = await FigureAsync(
            linked.GroupBy(item => item.MessageId).Select(group => group.Max(item => item.LinkedAtUtc)),
            todayStartUtc,
            cancellationToken);

        // The newest pictures the listed sets could hold between them. An
        // unbroken run longer than one set is cut from the oldest picture
        // read, so the chat view, which reads another page, can cut it elsewhere.
        var pictureSets = picturesReceived.Period == 0
            ? []
            : SetsOf(await SetHeadsAsync(
                    context,
                    pictures.OrderByDescending(message => message.TimestampUtc)
                        .ThenByDescending(message => message.Id)
                        .Take(WhatsAppOverview.MaximumPictureSets * WhatsAppPictureSets.MaximumPictures),
                    cancellationToken))
                .OrderBy(set => set[^1].Order)
                .Take(WhatsAppOverview.MaximumPictureSets)
                .ToList();

        var pairs = messagesLinked.Period == 0
            ? []
            : await linked
                .GroupBy(item => new { item.ChatId, item.CaseId })
                .Select(group => new
                {
                    group.Key.ChatId,
                    group.Key.CaseId,
                    Messages = group.Count(),
                    LinkedAtUtc = group.Max(item => item.LinkedAtUtc)
                })
                .OrderByDescending(pair => pair.LinkedAtUtc)
                .ThenBy(pair => pair.ChatId)
                .ThenBy(pair => pair.CaseId)
                .Take(WhatsAppOverview.MaximumLinkedRows)
                .ToListAsync(cancellationToken);
        var latest = new List<(Guid CaseId, DateTimeOffset LinkedAtUtc, int Messages, List<SetHead> Set)>(pairs.Count);
        if (pairs.Count > 0)
        {
            var oldestUtc = pairs[^1].LinkedAtUtc;
            var chatIds = pairs.Select(pair => pair.ChatId).Distinct().ToList();
            var caseIds = pairs.Select(pair => pair.CaseId).Distinct().ToList();
            // One message for each pair: of those linked last, the one sent last.
            var newest = await linked
                .Where(item => item.LinkedAtUtc >= oldestUtc
                    && chatIds.Contains(item.ChatId)
                    && caseIds.Contains(item.CaseId)
                    && !linked.Any(later => later.ChatId == item.ChatId
                        && later.CaseId == item.CaseId
                        && (later.LinkedAtUtc > item.LinkedAtUtc
                            || (later.LinkedAtUtc == item.LinkedAtUtc
                                && (later.TimestampUtc > item.TimestampUtc
                                    || (later.TimestampUtc == item.TimestampUtc
                                        && later.MessageId.CompareTo(item.MessageId) > 0))))))
                .ToListAsync(cancellationToken);
            // Pairs that tie on time can bring in a chat and a Case no row lists.
            newest.RemoveAll(item => !pairs.Any(pair => pair.ChatId == item.ChatId && pair.CaseId == item.CaseId));
            var newestIds = newest.Select(item => item.MessageId).Distinct().ToList();
            // Its set, whenever each picture was linked: the rest of a full set
            // on either side of it.
            var near = messages.Where(message => newestIds.Contains(message.Id));
            var aroundIds = await near
                .SelectMany(message => messages
                    .Where(other => other.ChatId == message.ChatId
                        && other.TimestampUtc <= message.TimestampUtc
                        && (other.TimestampUtc < message.TimestampUtc || other.Id.CompareTo(message.Id) <= 0))
                    .OrderByDescending(other => other.TimestampUtc)
                    .ThenByDescending(other => other.Id)
                    .Take(WhatsAppPictureSets.MaximumPictures)
                    .Select(other => other.Id))
                .ToListAsync(cancellationToken);
            aroundIds.AddRange(await near
                .SelectMany(message => messages
                    .Where(other => other.ChatId == message.ChatId
                        && other.TimestampUtc >= message.TimestampUtc
                        && (other.TimestampUtc > message.TimestampUtc || other.Id.CompareTo(message.Id) > 0))
                    .OrderBy(other => other.TimestampUtc)
                    .ThenBy(other => other.Id)
                    .Take(WhatsAppPictureSets.MaximumPictures - 1)
                    .Select(other => other.Id))
                .ToListAsync(cancellationToken));
            var headIds = aroundIds.Distinct().ToList();
            var linkedSets = SetsOf(await SetHeadsAsync(
                context, messages.Where(message => headIds.Contains(message.Id)), cancellationToken));
            foreach (var pair in pairs)
            {
                var message = newest.SingleOrDefault(item => item.ChatId == pair.ChatId && item.CaseId == pair.CaseId);
                if (message is not null
                    && linkedSets.SingleOrDefault(set => set.Any(head => head.Id == message.MessageId)) is { } found)
                {
                    latest.Add((pair.CaseId, pair.LinkedAtUtc, pair.Messages, found));
                }
            }
        }

        var rowIds = pictureSets.SelectMany(set => set).Select(head => head.Id)
            .Concat(latest.Select(item => item.Set[0].Id))
            .Distinct()
            .ToList();
        Dictionary<Guid, WhatsAppMessageRow> rows = rowIds.Count == 0
            ? new()
            : (await PageAsync(
                    context,
                    messages.Where(message => rowIds.Contains(message.Id)),
                    new WhatsAppPage(null, null, rowIds.Count),
                    cancellationToken))
                .ToDictionary(row => row.MessageId);

        // A message deleted, or unlinked, between the reads is left out. The pictures
        // of a set stand linked to the same Cases, so its first answers for them all.
        var latestLinked = new List<WhatsAppLinkedMessages>(latest.Count);
        foreach (var item in latest)
        {
            if (rows.TryGetValue(item.Set[0].Id, out var row)
                && row.Cases.FirstOrDefault(chip => chip.CaseId == item.CaseId) is { } standing)
            {
                latestLinked.Add(new(
                    item.CaseId, standing.CaseReference, item.LinkedAtUtc, item.Messages, row, item.Set.Count));
            }
        }

        return new WhatsAppOverview(
            true,
            picturesReceived,
            messagesLinked,
            [
                .. pictureSets
                    .Select(set => set.Where(head => rows.ContainsKey(head.Id)).Select(head => rows[head.Id]).ToList())
                    .Where(set => set.Count > 0)
                    .Select(set => new WhatsAppReceivedPictures(set))
            ],
            latestLinked);
    }

    /// <summary>One figure in one command, so today never exceeds the period.</summary>
    private static async Task<WhatsAppOverviewFigure> FigureAsync(
        IQueryable<DateTimeOffset> instants, DateTimeOffset todayStartUtc, CancellationToken cancellationToken)
    {
        var counts = await instants
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Period = group.Count(),
                Today = group.Count(instant => instant >= todayStartUtc)
            })
            .SingleOrDefaultAsync(cancellationToken);
        return counts is null ? new(0, 0) : new(counts.Today, counts.Period);
    }

    /// <summary>
    /// What places a message in a set, without its row: its position among the
    /// messages read (0 the newest) and the message straight before it in its chat.
    /// </summary>
    private sealed record SetHead(Guid Id, Guid ChatId, int Order, Guid? PreviousId, WhatsAppPictureSetPart Part);

    private static async Task<List<SetHead>> SetHeadsAsync(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages,
        CancellationToken cancellationToken)
    {
        var every = context.Set<RetainedWhatsAppMessageEntity>();
        var read = await (
                from message in messages
                join chat in context.Set<WhatsAppChatEntity>() on message.ChatId equals chat.Id
                orderby message.TimestampUtc descending, message.Id descending
                select new
                {
                    message.Id,
                    message.ChatId,
                    chat.DisplayName,
                    message.FromMe,
                    message.IsCollisionEngineersSender,
                    message.SenderDisplayName,
                    message.SenderPhoneNormalized,
                    message.TimestampUtc,
                    message.MessageType,
                    message.MimeType,
                    message.TriageDisposition,
                    ShowsPicture = message.RevokedAtUtc == null
                        && (message.FileHash != null || message.FileName != null || message.Thumbnail != null),
                    CarriesWords = !string.IsNullOrWhiteSpace(message.Body)
                        || !string.IsNullOrWhiteSpace(message.Caption)
                        || !string.IsNullOrWhiteSpace(message.QuotedBody)
                        || !string.IsNullOrWhiteSpace(message.QuotedStanzaId),
                    PreviousId = every
                        .Where(other => other.ChatId == message.ChatId
                            && other.TimestampUtc <= message.TimestampUtc
                            && (other.TimestampUtc < message.TimestampUtc || other.Id.CompareTo(message.Id) < 0))
                        .OrderByDescending(other => other.TimestampUtc)
                        .ThenByDescending(other => other.Id)
                        .Select(other => (Guid?)other.Id)
                        .FirstOrDefault()
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var ids = read.Select(item => item.Id).ToList();
        var cases = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => new { link.MessageId, link.CaseId })
                .ToListAsync(cancellationToken))
            .ToLookup(link => link.MessageId, link => link.CaseId);
        return
        [
            .. read.Select((item, order) => new SetHead(
                item.Id,
                item.ChatId,
                order,
                item.PreviousId,
                new WhatsAppPictureSetPart(
                    item.ShowsPicture && WhatsAppContentTypes.IsPicture(item.MessageType, item.MimeType),
                    WhatsAppPictureSets.SenderKey(
                        item.FromMe,
                        item.IsCollisionEngineersSender,
                        item.SenderDisplayName,
                        item.SenderPhoneNormalized,
                        item.DisplayName),
                    item.TimestampUtc,
                    item.CarriesWords,
                    item.TriageDisposition,
                    [.. cases[item.Id]])))
        ];
    }

    /// <summary>
    /// The heads as the sets the chat shows them in, each oldest first; a
    /// message that is no picture, or stands alone, is a set of one.
    /// </summary>
    private static List<List<SetHead>> SetsOf(List<SetHead> newestFirst)
    {
        var sets = new List<List<SetHead>>();
        foreach (var chat in newestFirst.GroupBy(head => head.ChatId))
        {
            List<SetHead>? set = null;
            foreach (var head in chat.OrderByDescending(head => head.Order))
            {
                if (set is not null
                    && head.PreviousId == set[^1].Id
                    && WhatsAppPictureSets.Continues(set[0].Part, set[^1].Part, head.Part, set.Count))
                {
                    set.Add(head);
                }
                else
                {
                    set = [head];
                    sets.Add(set);
                }
            }
        }

        return sets;
    }

    private static async Task<IQueryable<WhatsAppChatEntity>> FilterChatsAsync(
        PegasusDbContext context, WhatsAppChatQuery query, CancellationToken cancellationToken)
    {
        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var contactLinks = context.Set<WhatsAppChatContactLinkEntity>();
        var chats = context.Set<WhatsAppChatEntity>().AsQueryable();
        chats = query.Scope switch
        {
            WhatsAppChatScope.Groups => chats.Where(chat => chat.IsGroup),
            WhatsAppChatScope.Direct => chats.Where(chat => !chat.IsGroup),
            WhatsAppChatScope.SuggestedLinks => chats.Where(chat => contactLinks.Any(
                link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Suggested)),
            WhatsAppChatScope.NeedsCase => chats.Where(chat => messages.Any(
                message => message.ChatId == chat.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id))),
            // A chat marked unread without an unread message reads -1.
            WhatsAppChatScope.Unread => chats.Where(chat => chat.UnreadCount != 0),
            _ => chats
        };
        var organizations = context.Set<OrganizationEntity>();
        IQueryable<WhatsAppChatEntity> ConfirmedRole(string role) => chats.Where(chat => contactLinks.Any(
            link => link.ChatId == chat.Id
                && link.State == WhatsAppLinkStates.Confirmed
                && organizations.Any(organization => organization.Id == link.OrganizationId && organization.Role == role)));
        chats = query.Contact switch
        {
            WhatsAppContactFilter.Principal => ConfirmedRole("principal"),
            WhatsAppContactFilter.ClaimSource => ConfirmedRole("claim_source"),
            WhatsAppContactFilter.Repairer => ConfirmedRole("repairer"),
            WhatsAppContactFilter.Suggested => chats.Where(chat =>
                contactLinks.Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Suggested)
                && !contactLinks.Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Confirmed)),
            WhatsAppContactFilter.NoContact => chats.Where(chat => !contactLinks.Any(
                link => link.ChatId == chat.Id
                    && (link.State == WhatsAppLinkStates.Suggested || link.State == WhatsAppLinkStates.Confirmed))),
            _ => chats
        };
        if (query.AuditSeedCategory is { } category)
        {
            if (!string.Equals(category, WhatsAppAuditCategories.All, StringComparison.Ordinal))
            {
                chats = chats.Where(chat => chat.AuditSeedCategory == category);
            }
        }
        else
        {
            // A chat the audit called private or CE internal shows only when its category is asked for.
            chats = ShownByDefault(chats);
        }

        if (query.Search is { } text)
        {
            // A registration is read without its spaces and hyphens on both sides.
            var plate = text.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);
            var phone = PhoneDigits(text);
            var members = context.Set<WhatsAppGroupParticipantEntity>();
            var identities = context.Set<WhatsAppIdentityMappingEntity>();
            // Search the retained messages once, not once per chat. The result
            // contains only chat ids and is reused by the count and the page.
            var messageChats = await messages.AsNoTracking()
                .Where(message => (message.Body != null && message.Body.Contains(text))
                    || (message.Caption != null && message.Caption.Contains(text))
                    || (message.FileName != null && message.FileName.Contains(text))
                    || (plate != ""
                        && ((message.FreshRegistrationsJson != null
                                && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))
                            || (message.QuotedRegistrationsJson != null
                                && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate)))))
                .Select(message => message.ChatId)
                .Distinct()
                .ToArrayAsync(cancellationToken);
            chats = chats.Where(chat => chat.DisplayName.Contains(text)
                || EF.Parameter(messageChats).Contains(chat.Id)
                || contactLinks.Any(link => link.ChatId == chat.Id
                    && link.State != WhatsAppLinkStates.Dismissed
                    && organizations.Any(organization => organization.Id == link.OrganizationId
                        && organization.Name.Contains(text)))
                || (phone != ""
                    && ((chat.CounterpartyPhoneNormalized != null && chat.CounterpartyPhoneNormalized.Contains(phone))
                        || members.Any(member => member.ChatId == chat.Id
                            && member.PhoneNormalized != null
                            && member.PhoneNormalized.Contains(phone))
                        // A chat or member known by an @lid id has the number the reader mapped it to.
                        || identities.Any(identity => identity.NormalizedUkPhone != null
                            && identity.NormalizedUkPhone.Contains(phone)
                            && (identity.LidJid == chat.ChatJid
                                || members.Any(member => member.ChatId == chat.Id
                                    && member.ParticipantJid == identity.LidJid))))));
        }

        return chats;
    }

    public async Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>()
                join chat in context.Set<WhatsAppChatEntity>() on link.ChatId equals chat.Id
                where link.OrganizationId == organizationId && link.State != WhatsAppLinkStates.Dismissed
                select new WhatsAppContactChat(
                    chat.Id,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.MemberCount,
                    chat.LastActivityUtc,
                    link.State,
                    link.EvidenceKind,
                    link.EvidenceSummary,
                    link.Version))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return
        [
            .. rows
                .OrderBy(row => row.State == WhatsAppLinkStates.Confirmed ? -1 : WhatsAppLinkEvidence.Rank(row.EvidenceKind!, row.EvidenceSummary))
                .ThenByDescending(row => row.LastActivityUtc)
                .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
        ];
    }

    public async Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
        Guid organizationId,
        string text,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var own = context.Set<WhatsAppChatContactLinkEntity>().Where(link => link.OrganizationId == organizationId);
        return await (
                from chat in context.Set<WhatsAppChatEntity>()
                join item in own on chat.Id equals item.ChatId into links
                from link in links.DefaultIfEmpty()
                where chat.DisplayName.Contains(text)
                    && (link == null || link.State != WhatsAppLinkStates.Confirmed)
                    && (chat.AuditSeedCategory == null
                        || (chat.AuditSeedCategory != WhatsAppAuditCategories.Private
                            && chat.AuditSeedCategory != WhatsAppAuditCategories.CeInternal))
                orderby chat.LastActivityUtc descending, chat.Id
                select new WhatsAppContactChat(
                    chat.Id,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.MemberCount,
                    chat.LastActivityUtc,
                    link == null ? null : link.State,
                    link == null ? null : link.EvidenceKind,
                    link == null ? null : link.EvidenceSummary,
                    link == null ? (long?)null : link.Version))
            .AsNoTracking()
            .Take(WhatsAppContactChat.MaximumFound)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
        IReadOnlyList<Guid> organizationIds,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Where(link => link.State == WhatsAppLinkStates.Confirmed && organizationIds.Contains(link.OrganizationId))
            .GroupBy(link => link.OrganizationId)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken);
    }

    public async Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var chat = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(item => item.Id == chatId)
            .Select(item => new
            {
                item.Id,
                item.DisplayName,
                item.IsGroup,
                item.MemberCount,
                item.LastActivityUtc,
                item.UnreadCount,
                item.GroupDescription,
                item.AuditSeedCategory,
                item.AutoIngestImagesOverride,
                item.Version,
                MessageCount = messages.Count(message => message.ChatId == item.Id),
                NeedsCaseCount = messages.Count(message => message.ChatId == item.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id))
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (chat is null)
        {
            return null;
        }

        var members = await context.Set<WhatsAppGroupParticipantEntity>()
            .AsNoTracking()
            .Where(item => item.ChatId == chatId)
            .OrderBy(item => item.DisplayName)
            .ThenBy(item => item.ParticipantJid)
            .Select(item => new WhatsAppMemberRow(
                item.ParticipantJid, item.DisplayName, item.PhoneNormalized, item.IsAdmin || item.IsSuperAdmin))
            .ToListAsync(cancellationToken);
        var contacts = await ContactChipsAsync(context, [chatId], false, cancellationToken);
        return new(
            new WhatsAppChatRow(
                chat.Id,
                chat.DisplayName,
                chat.IsGroup,
                chat.MemberCount,
                chat.LastActivityUtc,
                chat.UnreadCount,
                chat.MessageCount,
                chat.NeedsCaseCount,
                null,
                null,
                null,
                contacts[chatId].ToList()),
            chat.Version,
            chat.GroupDescription,
            chat.AuditSeedCategory,
            chat.AutoIngestImagesOverride,
            members);
    }

    public async Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
        Guid chatId,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => message.ChatId == chatId),
            page,
            cancellationToken);
        return await WithReceiptsAsync(context, rows, cancellationToken);
    }

    /// <summary>
    /// The undecided messages the chat list shows, newest first, that were
    /// retained at or before the cutoff and that the automatic association is
    /// finished with: its own queue, narrowed to the chats it shows, to the
    /// types a Case can be about, and to photographs whose burst has settled
    /// and whose intake record is terminal, so a caller acting after the rule
    /// sees only what the rule left.
    /// </summary>
    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListUndecidedAsync(
        WhatsAppPage page,
        DateTimeOffset notRetainedAfterUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var shown = ShownByDefault(context.Set<WhatsAppChatEntity>().AsNoTracking()).Select(chat => chat.Id);
        var nonContent = WhatsAppContentTypes.NonContent;
        var messages = RuleFinished(
                context,
                Undecided(context, context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking())
                    .Where(message => message.RetainedAtUtc <= notRetainedAfterUtc && !nonContent.Contains(message.MessageType)))
            .Where(message => shown.Contains(message.ChatId));
        return await PageAsync(context, messages, page, cancellationToken);
    }

    /// <summary>
    /// The messages Pegasus kept in the window, of the types a Case can be
    /// about and of the chats the chat list shows by default, newest first by
    /// sent time.
    /// </summary>
    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListRetainedAsync(
        WhatsAppPage page,
        DateTimeOffset retainedAfterUtc,
        DateTimeOffset? retainedUntilUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var shown = ShownByDefault(context.Set<WhatsAppChatEntity>().AsNoTracking()).Select(chat => chat.Id);
        var nonContent = WhatsAppContentTypes.NonContent;
        var messages = context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .Where(message => message.RetainedAtUtc > retainedAfterUtc
                && !nonContent.Contains(message.MessageType)
                && shown.Contains(message.ChatId));
        if (retainedUntilUtc is { } until)
        {
            messages = messages.Where(message => message.RetainedAtUtc <= until);
        }

        return await PageAsync(context, messages, page, cancellationToken);
    }

    /// <summary>
    /// The messages the automatic association can have nothing more to do
    /// with: every message but a photograph, and a photograph only once its
    /// burst was set aside as unfileable, or once its receipt exists and
    /// nothing of its intake is still in motion. A receipt's intake is the
    /// Image Intake record and the Unidentified item that its receipt owns or
    /// that a submission group it belongs to owns (the group of a WhatsApp
    /// burst has one record for all its members, originated by one of them),
    /// and the intake work items of its staged receipt and of the group's
    /// members': all finished when no record awaits a Case, no Unidentified
    /// item is open, and every work item completed or failed for good. With
    /// no work item at all the routing has not reached it. A photograph still
    /// settling, or whose intake may still merge, stays for the rule. This is
    /// not evidence the rule ran: the caller's write asks the rule again.
    /// </summary>
    internal static IQueryable<RetainedWhatsAppMessageEntity> RuleFinished(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages)
    {
        var records = context.Set<ImageIntakeEntity>().AsNoTracking();
        var items = context.Set<UnidentifiedItemEntity>().AsNoTracking();
        var evaluations = context.Set<IntakeEvaluationEntity>().AsNoTracking();
        var members = context.Set<IntakeSubmissionGroupMemberEntity>().AsNoTracking();
        var groups = context.Set<IntakeSubmissionGroupEntity>().AsNoTracking();
        var work = context.Set<IntakeWorkItemEntity>().AsNoTracking();
        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var byReceipt = UnidentifiedOriginKind.Receipt.ToString();
        var byGroup = UnidentifiedOriginKind.SubmissionGroup.ToString();
        var open = UnidentifiedState.Open.ToString();
        var completed = EfIntakeWorkStore.ToCode(IntakeWorkState.Completed);
        var failed = EfIntakeWorkStore.ToCode(IntakeWorkState.Failed);
        var image = WhatsAppContentTypes.Image;
        var skipped = WhatsAppBurstIntake.SkippedKey;
        var alreadyHeld = WhatsAppBurstIntake.AlreadyHeldKey;

        // The submission groups a processed receipt belongs to: through the
        // evaluation of the staged receipt of each of their members.
        var groupsOf = from evaluation in evaluations
                       join member in members on evaluation.StagedReceiptId equals member.StagedReceiptId
                       select new { evaluation.ProcessedReceiptId, member.GroupId };

        // The work items that are the receipt's: of its own staged receipts
        // (the evaluations into it), or of a staged receipt of a member of a
        // group it belongs to. The groups come first, so one member's finished
        // work does not pass another's still-running intake in the same burst;
        // and every member a group declares must have arrived.
        return messages.Where(message => message.MessageType != image
            || message.MediaBurstKey == skipped
            || message.MediaBurstKey == alreadyHeld
            || (message.IntakeReceiptId != null
                && !records.Any(record =>
                    (record.OriginReceiptId == message.IntakeReceiptId
                        || (record.SubmissionGroupId != null && groupsOf.Any(link =>
                            link.ProcessedReceiptId == message.IntakeReceiptId && link.GroupId == record.SubmissionGroupId)))
                    && record.LifecycleState == awaiting)
                && !items.Any(item =>
                    ((item.OriginKind == byReceipt && item.OriginId == message.IntakeReceiptId)
                        || (item.OriginKind == byGroup && groupsOf.Any(link =>
                            link.ProcessedReceiptId == message.IntakeReceiptId && link.GroupId == item.OriginId)))
                    && item.State == open)
                && !groups.Any(group =>
                    group.DiscardedAtUtc == null
                    && groupsOf.Any(link => link.ProcessedReceiptId == message.IntakeReceiptId && link.GroupId == group.Id)
                    && group.ExpectedMemberCount > members.Count(member => member.GroupId == group.Id))
                && work.Any(item => item.ProcessedReceiptId == message.IntakeReceiptId
                    || evaluations.Any(evaluation =>
                        evaluation.ProcessedReceiptId == message.IntakeReceiptId && evaluation.StagedReceiptId == item.StagedReceiptId)
                    || members.Any(member =>
                        member.StagedReceiptId == item.StagedReceiptId
                        && groupsOf.Any(link => link.ProcessedReceiptId == message.IntakeReceiptId && link.GroupId == member.GroupId)))
                && !work.Any(item =>
                    (item.ProcessedReceiptId == message.IntakeReceiptId
                        || evaluations.Any(evaluation =>
                            evaluation.ProcessedReceiptId == message.IntakeReceiptId && evaluation.StagedReceiptId == item.StagedReceiptId)
                        || members.Any(member =>
                            member.StagedReceiptId == item.StagedReceiptId
                            && groupsOf.Any(link => link.ProcessedReceiptId == message.IntakeReceiptId && link.GroupId == member.GroupId)))
                    && item.State != completed
                    && item.State != failed)));
    }

    public async Task<WhatsAppMessageWindow?> ReadWindowAsync(
        Guid messageId,
        int before,
        int after,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var target = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId)
            .Select(message => new { message.Id, message.ChatId, message.TimestampUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return null;
        }

        var chatId = target.ChatId;
        var at = target.TimestampUtc;
        var targetId = target.Id;
        // The database orders and compares the ids, as a page does.
        var earlier = before <= 0
            ? new List<Guid>()
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .AsNoTracking()
                .Where(message => message.ChatId == chatId
                    && (message.TimestampUtc < at
                        || (message.TimestampUtc == at && message.Id.CompareTo(targetId) < 0)))
                .OrderByDescending(message => message.TimestampUtc)
                .ThenByDescending(message => message.Id)
                .Select(message => message.Id)
                .Take(before)
                .ToListAsync(cancellationToken);
        var later = after <= 0
            ? new List<Guid>()
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .AsNoTracking()
                .Where(message => message.ChatId == chatId
                    && (message.TimestampUtc > at
                        || (message.TimestampUtc == at && message.Id.CompareTo(targetId) > 0)))
                .OrderBy(message => message.TimestampUtc)
                .ThenBy(message => message.Id)
                .Select(message => message.Id)
                .Take(after)
                .ToListAsync(cancellationToken);
        var ids = new List<Guid>(earlier.Count + later.Count + 1);
        ids.AddRange(earlier);
        ids.Add(targetId);
        ids.AddRange(later);
        var page = await SelectPageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => ids.Contains(message.Id)),
            new WhatsAppPage(null, null, ids.Count),
            cancellationToken);
        var plateReads = await PlateReadsOfAsync(context, page, cancellationToken);
        var rows = await RowsOf(context, page, cancellationToken);
        var threaded = await WithReceiptsAsync(context, rows, cancellationToken);
        return rows.Count == 0
            ? null
            : new WhatsAppMessageWindow(chatId, rows[0].ChatName, targetId, [.. Enumerable.Reverse(threaded)])
            {
                PlateReads = plateReads
            };
    }

    /// <summary>
    /// The plate reads of the page's photographs, by message: one read of the
    /// Image Intake receipts its messages' bursts settled into, for the
    /// receipts that exist. A revoked message's reads are neither looked up
    /// nor returned: what it carried is gone, and a neighbouring message must
    /// not take a vehicle from it.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppPlateRead>>> PlateReadsOfAsync(
        PegasusDbContext context,
        IReadOnlyList<PageMessage> page,
        CancellationToken cancellationToken)
    {
        var live = page.Where(row => row.Message.RevokedAtUtc is null).ToList();
        var receipts = live
            .Where(row => row.Message.IntakeReceiptId is { } receipt && receipt != Guid.Empty)
            .Select(row => row.Message.IntakeReceiptId!.Value)
            .Distinct()
            .ToList();
        if (receipts.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<WhatsAppPlateRead>>();
        }

        var readings = (await context.Set<ImageVrmSuggestionEntity>()
                .AsNoTracking()
                .Where(item => receipts.Contains(item.IntakeReceiptId))
                .OrderBy(item => item.OccurredAtUtc)
                .Select(item => new
                {
                    item.IntakeReceiptId,
                    item.SuggestedRegistration,
                    item.Confidence,
                    item.Outcome,
                    item.Disposition
                })
                .ToListAsync(cancellationToken))
            .ToLookup(
                item => item.IntakeReceiptId,
                item => new WhatsAppPlateRead(item.SuggestedRegistration, item.Confidence, item.Outcome, item.Disposition));
        return live
            .Where(row => row.Message.IntakeReceiptId is { } receipt && readings[receipt].Any())
            .ToDictionary(
                row => row.Message.Id,
                row => (IReadOnlyList<WhatsAppPlateRead>)[.. readings[row.Message.IntakeReceiptId!.Value]]);
    }

    private static async Task<IReadOnlyList<WhatsAppThreadMessage>> WithReceiptsAsync(
        PegasusDbContext context,
        IReadOnlyList<WhatsAppMessageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var receipts = await ReceiptsAsync(
            context,
            rows.Where(row => row.FromMe).Select(row => row.MessageId).ToList(),
            cancellationToken);
        return
        [
            .. rows.Select(row => new WhatsAppThreadMessage(
                row,
                receipts.TryGetValue(row.MessageId, out var messageReceipts)
                    ? messageReceipts
                    : Array.Empty<WhatsAppReceiptRow>()))
        ];
    }

    /// <summary>
    /// The receipts of the given messages by message, each by receiver. A
    /// list with no message reads nothing.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>>> ReceiptsAsync(
        PegasusDbContext context,
        List<Guid> messageIds,
        CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>>();
        }

        var receipts = await context.Set<WhatsAppMessageReceiptEntity>()
            .AsNoTracking()
            .Where(item => messageIds.Contains(item.MessageId))
            .OrderBy(item => item.ReceiverJid)
            .ToListAsync(cancellationToken);
        return receipts
            .GroupBy(item => item.MessageId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<WhatsAppReceiptRow>)group.Select(item => new WhatsAppReceiptRow(
                    item.ReceiverJid, item.ReceiverDisplayName, item.DeliveredAtUtc, item.ReadAtUtc, item.PlayedAtUtc))
                    .ToList());
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
        string text,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message =>
                (message.Body != null && message.Body.Contains(text))
                || (message.Caption != null && message.Caption.Contains(text))
                || (message.FileName != null && message.FileName.Contains(text))),
            page,
            cancellationToken);
    }

    /// <summary>
    /// The contacts of each chat that are suggested or confirmed, confirmed
    /// first; only the confirmed ones when <paramref name="confirmedOnly"/> is
    /// set. A dismissed link is never shown.
    /// </summary>
    private static async Task<ILookup<Guid, WhatsAppContactChip>> ContactChipsAsync(
        PegasusDbContext context,
        IReadOnlyList<Guid> chatIds,
        bool confirmedOnly,
        CancellationToken cancellationToken)
    {
        var links = context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => chatIds.Contains(link.ChatId));
        links = confirmedOnly
            ? links.Where(link => link.State == WhatsAppLinkStates.Confirmed)
            : links.Where(link => link.State != WhatsAppLinkStates.Dismissed);
        return (await (
                from link in links
                join organization in context.Set<OrganizationEntity>() on link.OrganizationId equals organization.Id
                select new
                {
                    link.ChatId,
                    Chip = new WhatsAppContactChip(
                        link.Id,
                        link.OrganizationId,
                        organization.Name,
                        organization.Role,
                        link.State,
                        link.EvidenceKind,
                        link.EvidenceSummary,
                        link.RelationshipNote,
                        link.Version)
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken))
        // Confirmed first, then the best evidenced suggestion, then by name.
        .OrderBy(item => item.Chip.State == WhatsAppLinkStates.Confirmed ? 0 : 1)
        .ThenBy(item => WhatsAppLinkEvidence.Rank(item.Chip.EvidenceKind, item.Chip.EvidenceSummary))
        .ThenBy(item => item.Chip.ContactName, StringComparer.OrdinalIgnoreCase)
        .ToLookup(item => item.ChatId, item => item.Chip);
    }

    /// <summary>
    /// The digits a phone number is looked for by, without the country code
    /// or the leading 0 a stored number may or may not carry; empty when the
    /// text is not a phone number.
    /// </summary>
    private static string PhoneDigits(string text)
    {
        if (!text.All(character => char.IsAsciiDigit(character) || character is ' ' or '+' or '-' or '(' or ')' or '.'))
        {
            return string.Empty;
        }

        var digits = WhatsAppIngestPolicy.NormalizePhone(text);
        return digits.StartsWith("44", StringComparison.Ordinal) ? digits[2..] : digits;
    }

    private static string? Clip(string? text) =>
        text is { Length: > LastMessageTextLength } ? text[..LastMessageTextLength] : text;

    private const int LastMessageTextLength = 200;

    /// <summary>
    /// One page of <paramref name="messages"/>, newest first and after the
    /// page's position, with the Cases each message stands linked to.
    /// </summary>
    internal static async Task<IReadOnlyList<WhatsAppMessageRow>> PageAsync(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages,
        WhatsAppPage page,
        CancellationToken cancellationToken) =>
        await RowsOf(context, await SelectPageAsync(context, messages, page, cancellationToken), cancellationToken);

    /// <summary>A record of the page projection, before it becomes rows: what a row shows and its chat's facts.</summary>
    internal sealed record PageMessage(
        RetainedWhatsAppMessageEntity Message,
        bool HasThumbnail,
        string DisplayName,
        bool IsGroup,
        bool? AutoIngestImagesOverride,
        bool Confirmed,
        AttachmentOutcomeRecord? IntakeRecord);

    /// <summary>
    /// One page of <paramref name="messages"/>, newest first and after the
    /// page's position: what a row shows of each message, without the picture's
    /// bytes (they are read one at a time when opened).
    /// </summary>
    internal static async Task<IReadOnlyList<PageMessage>> SelectPageAsync(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        if (page.MessageFilter is { } filter)
        {
            if (filter.Direction is WhatsAppMessageDirection.Outbound)
            {
                messages = messages.Where(message => message.FromMe || message.IsCollisionEngineersSender);
            }
            else if (filter.Direction is WhatsAppMessageDirection.Inbound)
            {
                messages = messages.Where(message => !message.FromMe && !message.IsCollisionEngineersSender);
            }
            if (filter.UnreadOnly)
            {
                messages = messages.Where(message => message.IsUnreadInChat);
            }
            if (filter.HasMedia is true)
            {
                messages = messages.Where(message => message.FileHash != null || message.FileName != null);
            }
            else if (filter.HasMedia is false)
            {
                messages = messages.Where(message => message.FileHash == null && message.FileName == null);
            }
            if (filter.UntilUtc is { } until)
            {
                messages = messages.Where(message => message.TimestampUtc < until);
            }
        }

        var hasPosition = page.BeforeUtc is not null && page.BeforeId is not null;
        var beforeAt = page.BeforeUtc ?? DateTimeOffset.MaxValue;
        var beforeId = page.BeforeId ?? Guid.Empty;
        // MediaBurstKey names this member, including the ordinal after the
        // first. Follow its staged receipt into the group in the page read.
        var holders =
            from staged in context.IntakeStagedReceipts
            join member in context.IntakeSubmissionGroupMembers on staged.Id equals member.StagedReceiptId
            join work in context.IntakeWorkItems on staged.Id equals work.StagedReceiptId
            // Registration, including the origin's, writes a history row.
            // An unreadable sibling can instead have its own Unidentified item.
            join record in context.ImageIntakes.Where(row => row.SubmissionGroupId != null)
                on (context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == work.ProcessedReceiptId
                    && history.EventType == "image_intake_registered") ? (Guid?)member.GroupId : null)
                equals record.SubmissionGroupId into records
            from image in records.DefaultIfEmpty()
            join unresolved in context.UnidentifiedItems.Where(row => row.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup))
                on member.GroupId equals unresolved.OriginId into items
            from item in items.DefaultIfEmpty()
            join individual in context.UnidentifiedItems.Where(row => row.OriginKind == nameof(UnidentifiedOriginKind.Receipt))
                on work.ProcessedReceiptId equals (Guid?)individual.OriginId into individuals
            from own in individuals.DefaultIfEmpty()
            where staged.SourceChannel == "whatsapp" && member.Group.DiscardedAtUtc == null
                && (image != null ? image.MergedIntoCaseId == null
                    : item != null ? item.State == nameof(UnidentifiedState.Open)
                        || item.ResolutionTargetKind == nameof(UnidentifiedResolutionTargetKind.Closed)
                    : own != null && (own.State == nameof(UnidentifiedState.Open)
                        || own.ResolutionTargetKind == nameof(UnidentifiedResolutionTargetKind.Closed)))
            select new
            {
                staged.ExternalReceiptToken,
                Kind = image != null ? AttachmentOutcomeRecordKind.ImageIntake : AttachmentOutcomeRecordKind.Unidentified,
                Id = image != null ? image.Id : item != null ? item.Id : own.Id,
                Reference = image != null ? image.ImageIntakeReference : item != null ? item.Reference : own.Reference
            };
        // The database orders and compares the ids; the rows are kept in the
        // order it returns them, so the position the next page starts from is
        // the one this page ended on.
        var window = messages.Where(message => !hasPosition
                || message.TimestampUtc < beforeAt
                || (message.TimestampUtc == beforeAt && message.Id.CompareTo(beforeId) < 0))
            .OrderByDescending(message => message.TimestampUtc).ThenByDescending(message => message.Id)
            .Take(page.Take);
        // Each staged token has at most one membership, and each group
        // at most one record of each kind. Join the bounded page directly
        // without ranking every retained WhatsApp receipt.
        var rows = await (
                from message in window
                join chat in context.Set<WhatsAppChatEntity>() on message.ChatId equals chat.Id
                join record in holders on message.MediaBurstKey equals record.ExternalReceiptToken into records
                from holder in records.DefaultIfEmpty()
                orderby message.TimestampUtc descending, message.Id descending
                select new
                {
                    Message = new RetainedWhatsAppMessageEntity
                    {
                        Id = message.Id,
                        ChatId = message.ChatId,
                        ProviderMessageId = message.ProviderMessageId,
                        FromMe = message.FromMe,
                        IsCollisionEngineersSender = message.IsCollisionEngineersSender,
                        SenderDisplayName = message.SenderDisplayName,
                        SenderPhoneNormalized = message.SenderPhoneNormalized,
                        TimestampUtc = message.TimestampUtc,
                        MessageType = message.MessageType,
                        Body = message.Body,
                        Caption = message.Caption,
                        FileName = message.FileName,
                        MimeType = message.MimeType,
                        FileSize = message.FileSize,
                        FileHash = message.FileHash,
                        IsMediaLocallyCachedOnHost = message.IsMediaLocallyCachedOnHost,
                        StagedBlobKey = message.StagedBlobKey,
                        StagedBlobSha256 = message.StagedBlobSha256,
                        LocationText = message.LocationText,
                        Latitude = message.Latitude,
                        Longitude = message.Longitude,
                        PollName = message.PollName,
                        EventName = message.EventName,
                        RetainedAtUtc = message.RetainedAtUtc,
                        QuotedStanzaId = message.QuotedStanzaId,
                        QuotedBody = message.QuotedBody,
                        ReactionsJson = message.ReactionsJson,
                        FreshRegistrationsJson = message.FreshRegistrationsJson,
                        QuotedRegistrationsJson = message.QuotedRegistrationsJson,
                        RevokedAtUtc = message.RevokedAtUtc,
                        LatestEditTimestampUtc = message.LatestEditTimestampUtc,
                        AckStatus = message.AckStatus,
                        TriageDisposition = message.TriageDisposition,
                        Version = message.Version,
                        IntakeReceiptId = message.IntakeReceiptId
                    },
                    HolderId = (Guid?)holder.Id,
                    HolderKind = (AttachmentOutcomeRecordKind?)holder.Kind,
                    HolderReference = holder.Reference,
                    HasThumbnail = message.Thumbnail != null,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.AutoIngestImagesOverride,
                    Confirmed = context.Set<WhatsAppChatContactLinkEntity>()
                        .Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Confirmed)
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return
        [
            .. rows.Select(row => new PageMessage(
                row.Message, row.HasThumbnail, row.DisplayName, row.IsGroup, row.AutoIngestImagesOverride, row.Confirmed,
                row.Message.RevokedAtUtc is null && row.HolderId is { } id && row.HolderKind is { } kind
                    ? new AttachmentOutcomeRecord(kind, id, row.HolderReference) : null))
        ];
    }

    private static async Task<IReadOnlyList<WhatsAppMessageRow>> RowsOf(
        PegasusDbContext context,
        IReadOnlyList<PageMessage> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(row => row.Message.Id).ToList();
        var standing = await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                join kase in context.Cases on link.CaseId equals kase.Id
                where ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null
                orderby link.LinkedAtUtc
                select new
                {
                    link.MessageId,
                    link.Id,
                    link.CaseId,
                    kase.Reference,
                    link.LinkReason,
                    link.LinkedAtUtc,
                    link.LinkedByActor,
                    link.PromotedCaseDocumentId,
                    link.CaseManualChaseId,
                    link.CaseQueryId
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // Use the hash of Pegasus's staged bytes, never WhatsApp's file
        // metadata. The unique owner index is keyed by Case and hash.
        var pictures = rows.Select(row => row.Message)
            .Where(message => message.RevokedAtUtc == null && message.StagedBlobKey != null
                && message.StagedBlobSha256 != null && InstructionEvidenceImages.IsImage(message.MimeType?.Trim()))
            .ToDictionary(message => message.Id, message => message.StagedBlobSha256!.ToLowerInvariant());
        var wanted = standing.Where(link => link.PromotedCaseDocumentId == null && pictures.ContainsKey(link.MessageId))
            .Select(link => new EfDocumentCustodyStore.HeldImage(link.CaseId, pictures[link.MessageId]))
            .Distinct().ToArray();
        var held = new HashSet<(Guid CaseId, string Hash)>();
        if (wanted.Length > 0)
        {
            var matches = await EfDocumentCustodyStore.HeldImagesAsync(context, wanted, cancellationToken);
            held.UnionWith(matches.Select(item => (item.CaseId, item.Sha256.ToLowerInvariant())));
        }
        var chips = standing.ToLookup(
                item => item.MessageId,
                item => new WhatsAppCaseChip(
                    item.Id,
                    item.CaseId,
                    item.Reference,
                    item.LinkReason,
                    item.LinkedAtUtc,
                    item.LinkedByActor == EfWhatsAppCaseAssociationStore.SystemActorId,
                    item.PromotedCaseDocumentId,
                    item.CaseManualChaseId,
                    item.CaseQueryId)
                {
                    HeldOnCaseByContent = item.PromotedCaseDocumentId is null
                        && pictures.TryGetValue(item.MessageId, out var hash) && held.Contains((item.CaseId, hash))
                });
        var ended = (await (
                    from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                    join kase in context.Cases on link.CaseId equals kase.Id
                    where ids.Contains(link.MessageId) && link.UnlinkedAtUtc != null
                    orderby link.UnlinkedAtUtc
                    select new { link.MessageId, link.CaseId, kase.Reference, link.UnlinkedAtUtc, link.UnlinkReason })
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .ToLookup(
                item => item.MessageId,
                item => new WhatsAppEndedLink(item.CaseId, item.Reference, item.UnlinkedAtUtc!.Value, item.UnlinkReason));

        return
        [
            .. rows
                .Select(row => RowOf(
                    row.Message,
                    row.HasThumbnail,
                    row.DisplayName,
                    row.IsGroup,
                    chips[row.Message.Id].ToList(),
                    ended[row.Message.Id].ToList(),
                    row.Confirmed,
                    row.AutoIngestImagesOverride) with { IntakeRecord = row.IntakeRecord })
        ];
    }

    private static WhatsAppMessageRow RowOf(
        RetainedWhatsAppMessageEntity message,
        bool hasThumbnail,
        string chatName,
        bool chatIsGroup,
        List<WhatsAppCaseChip> cases,
        IReadOnlyList<WhatsAppEndedLink> endedLinks,
        bool chatHasConfirmedContact,
        bool? chatCollectsFiles)
    {
        var revoked = message.RevokedAtUtc is not null;
        return new(
            message.Id,
            message.ProviderMessageId,
            message.ChatId,
            chatName,
            chatIsGroup,
            message.FromMe,
            message.IsCollisionEngineersSender,
            message.SenderDisplayName,
            message.SenderPhoneNormalized,
            message.TimestampUtc,
            message.MessageType,
            message.Body,
            message.Caption,
            message.FileName,
            message.MimeType,
            message.FileSize,
            message.FileHash is not null || message.FileName is not null,
            message.StagedBlobKey is not null,
            message.IsMediaLocallyCachedOnHost,
            cases.Count > 0 && EfWhatsAppStore.LinkAsksForFile(message),
            revoked,
            message.LatestEditTimestampUtc,
            message.AckStatus,
            message.QuotedBody,
            message.QuotedStanzaId,
            ListOf(message.FreshRegistrationsJson),
            ListOf(message.QuotedRegistrationsJson),
            ReactionsOf(message.ReactionsJson),
            cases,
            endedLinks,
            chatHasConfirmedContact,
            chatCollectsFiles,
            message.TriageDisposition,
            message.Version)
        {
            HasThumbnail = !revoked && hasThumbnail,
            LocationText = revoked ? null : message.LocationText,
            Latitude = revoked ? null : message.Latitude,
            Longitude = revoked ? null : message.Longitude,
            PollName = revoked ? null : message.PollName,
            EventName = revoked ? null : message.EventName,
            RetainedAtUtc = message.RetainedAtUtc
        };
    }

    /// <summary>
    /// The messages the automatic association may link and the chat list counts
    /// as needing a Case: not revoked, undecided and with no Case link in any
    /// state, a link staff ended included. One predicate for every read of them.
    /// </summary>
    internal static IQueryable<RetainedWhatsAppMessageEntity> Undecided(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages) =>
        messages.Where(message => message.RevokedAtUtc == null
            && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
            && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == message.Id));

    /// <summary>The chats the chat list shows unless a category is asked for: not one the audit called private or CE internal.</summary>
    internal static IQueryable<WhatsAppChatEntity> ShownByDefault(IQueryable<WhatsAppChatEntity> chats) =>
        chats.Where(chat => chat.AuditSeedCategory == null
            || (chat.AuditSeedCategory != WhatsAppAuditCategories.Private
                && chat.AuditSeedCategory != WhatsAppAuditCategories.CeInternal));

    private static readonly JsonSerializerOptions ReactionJson = new(JsonSerializerDefaults.Web);

    private static List<WhatsAppReactionView> ReactionsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<WhatsAppReactionView>>(json, ReactionJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The strings of a stored JSON list; none when it is empty or unreadable.</summary>
    internal static IReadOnlyList<string> ListOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
