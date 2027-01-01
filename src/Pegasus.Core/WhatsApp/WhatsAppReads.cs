using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.WhatsApp;

/// <summary>The established sender sides used by the Case WhatsApp feed.</summary>
public enum WhatsAppMessageDirection
{
    Inbound,
    Outbound
}

/// <summary>Optional message-level restrictions, applied before pagination.</summary>
public sealed record WhatsAppMessageListFilter(
    WhatsAppMessageDirection? Direction,
    bool UnreadOnly,
    DateTimeOffset? UntilUtc,
    bool? HasMedia = null);

/// <summary>
/// One page of messages, newest first, read after the last message of the
/// page before it (its time and id). A page with no position is the newest.
/// </summary>
public sealed record WhatsAppPage(DateTimeOffset? BeforeUtc, Guid? BeforeId, int Take)
{
    public const int DefaultTake = 50;
    public const int MaximumTake = 100;

    public static WhatsAppPage Newest { get; } = new(null, null, DefaultTake);

    public WhatsAppMessageListFilter? MessageFilter { get; init; }

    /// <summary>The page as the store reads it: a size from 1 to 100, and a position only when it has both parts.</summary>
    public WhatsAppPage Normalized() => this with
    {
        BeforeUtc = BeforeUtc is not null && BeforeId is not null ? BeforeUtc : null,
        BeforeId = BeforeUtc is not null && BeforeId is not null ? BeforeId : null,
        Take = Take <= 0 ? DefaultTake : Math.Min(Take, MaximumTake)
    };
}

/// <summary>A message's standing link to a Case, as a chip on it.</summary>
public sealed record WhatsAppCaseChip(
    Guid LinkId,
    Guid CaseId,
    string CaseReference,
    string LinkReason,
    DateTimeOffset LinkedAtUtc,
    bool LinkedBySystem,
    Guid? PromotedCaseDocumentId,
    Guid? CaseManualChaseId,
    Guid? CaseQueryId)
{
    /// <summary>
    /// Whether this Case already holds the message's file by another route
    /// (for example, a Vehicle images merge) even when this message link was
    /// not the one that filed it.
    /// </summary>
    public bool HeldOnCaseByContent { get; init; }

    /// <summary>Whether the message's file is already on this Case, by direct filing or by another route.</summary>
    public bool IsFiledOnCase => PromotedCaseDocumentId is not null || HeldOnCaseByContent;
}

/// <summary>A link of the message to a Case that staff ended.</summary>
public sealed record WhatsAppEndedLink(
    Guid CaseId,
    string CaseReference,
    DateTimeOffset UnlinkedAtUtc,
    string? UnlinkReason);

/// <summary>
/// One retained message as a page shows it. <see cref="FileKept"/> says the
/// file is held by Pegasus and can be opened; a file the office PC has not
/// cached, or Pegasus has not been sent, is a file with nothing to open.
/// <see cref="LinkAsksForFile"/> says the message's standing link to a Case asks
/// the office PC for the file. <see cref="ChatCollectsFiles"/>
/// is the chat's own file setting, null when it follows the standing one.
/// <see cref="HasThumbnail"/> says a small picture of it can
/// be opened (<see cref="ReadWhatsAppMedia.ThumbnailAsync"/>) whether or not
/// Pegasus holds the file. A revoked message has neither a picture nor a place.
/// <see cref="Decision"/> says whether the message is undecided or marked as
/// needing no Case or as a pre-Pegasus job (<see cref="WhatsAppTriageDecision"/>),
/// as the stored code reads. <see cref="Version"/> is the message's stored
/// version: it moves on every edit, reaction, revocation and file arrival, so
/// a link or mark asked to act only on what the caller read can expect it.
/// </summary>
public sealed record WhatsAppMessageRow(
    Guid MessageId,
    string ProviderMessageId,
    Guid ChatId,
    string ChatName,
    bool ChatIsGroup,
    bool FromMe,
    bool IsCollisionEngineersSender,
    string? SenderName,
    string? SenderPhone,
    DateTimeOffset TimestampUtc,
    string MessageType,
    string? Body,
    string? Caption,
    string? FileName,
    string? MimeType,
    long? FileSize,
    bool HasFile,
    bool FileKept,
    bool CachedOnOfficePc,
    bool LinkAsksForFile,
    bool Revoked,
    DateTimeOffset? EditedAtUtc,
    int? AckStatus,
    string? QuotedBody,
    string? QuotedStanzaId,
    IReadOnlyList<string> Registrations,
    IReadOnlyList<string> QuotedRegistrations,
    IReadOnlyList<WhatsAppReactionView> Reactions,
    IReadOnlyList<WhatsAppCaseChip> Cases,
    IReadOnlyList<WhatsAppEndedLink> EndedLinks,
    bool ChatHasConfirmedContact,
    bool? ChatCollectsFiles,
    string Decision,
    long Version)
{
    /// <summary>The feed's record chip. Automation reads the existing message contract.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AttachmentOutcomeRecord? IntakeRecord { get; init; }

    public bool HasThumbnail { get; init; }

    /// <summary>The words a shared location carries.</summary>
    public string? LocationText { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public string? PollName { get; init; }

    public string? EventName { get; init; }

    /// <summary>When Pegasus kept the message, which can be later than when it was sent.</summary>
    public DateTimeOffset RetainedAtUtc { get; init; }
}

/// <summary>One reaction on a message.</summary>
public sealed record WhatsAppReactionView(string? SenderJid, string? Emoji, DateTimeOffset? TimestampUtc);

/// <summary>Who has been sent, has read or has played an outbound message, per receiver.</summary>
public sealed record WhatsAppReceiptRow(
    string ReceiverJid,
    string? ReceiverName,
    DateTimeOffset? DeliveredAtUtc,
    DateTimeOffset? ReadAtUtc,
    DateTimeOffset? PlayedAtUtc);

public sealed record WhatsAppThreadMessage(WhatsAppMessageRow Message, IReadOnlyList<WhatsAppReceiptRow> Receipts);

/// <summary>A chat's link to a contact that is suggested or confirmed (a dismissed one is not shown).</summary>
public sealed record WhatsAppContactChip(
    Guid LinkId,
    Guid OrganizationId,
    string ContactName,
    string ContactRole,
    string State,
    string EvidenceKind,
    string? EvidenceSummary,
    string? Note,
    long Version);

/// <summary>
/// What a page of messages shows beside them on a Case: the receipts of the
/// page's outbound messages and each page chat's confirmed contacts. A
/// message or a chat with none is absent.
/// </summary>
public sealed record WhatsAppPageDetails(
    IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>> Receipts,
    IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppContactChip>> ChatContacts);

/// <summary>Which chats a list holds.</summary>
public enum WhatsAppChatScope
{
    All,
    Groups,
    Direct,

    /// <summary>Chats with at least one suggested contact link.</summary>
    SuggestedLinks,

    /// <summary>Chats with at least one message that is not revoked, is undecided and has no Case link in any state.</summary>
    NeedsCase,

    /// <summary>Chats the office PC reports unread messages in, or marked unread.</summary>
    Unread
}

/// <summary>Which contact a chat has, among its suggested and confirmed links.</summary>
public enum WhatsAppContactFilter
{
    Any,

    /// <summary>A confirmed Principal contact.</summary>
    Principal,

    /// <summary>A confirmed Claim Source contact.</summary>
    ClaimSource,

    /// <summary>A confirmed Repairer contact.</summary>
    Repairer,

    /// <summary>A suggested contact and none confirmed.</summary>
    Suggested,

    /// <summary>No suggested and no confirmed contact.</summary>
    NoContact
}

/// <summary>
/// The categories a chat may carry. The audit of the old system gave the
/// first ones; staff set a chat's category since (<see cref="SetWhatsAppChatCategory"/>).
/// </summary>
public static class WhatsAppAuditCategories
{
    public const string Business = "Business";
    public const string CeInternal = "CE internal";
    public const string Private = "Private";

    /// <summary>Asks for every chat whatever its category, those hidden by default included.</summary>
    public const string All = "All";

    /// <summary>
    /// The category a chat can be given, as it is stored, for a name written
    /// in any case; null for anything else, <see cref="All"/> included.
    /// </summary>
    public static string? Settable(string? category)
    {
        var name = category?.Trim();
        return string.Equals(name, Business, StringComparison.OrdinalIgnoreCase) ? Business
            : string.Equals(name, CeInternal, StringComparison.OrdinalIgnoreCase) ? CeInternal
            : string.Equals(name, Private, StringComparison.OrdinalIgnoreCase) ? Private
            : null;
    }

    /// <summary>Whether a chat of the category is left out of the chat list unless the list asks for a category.</summary>
    public static bool HiddenByDefault(string? category) =>
        string.Equals(category, CeInternal, StringComparison.Ordinal)
        || string.Equals(category, Private, StringComparison.Ordinal);
}

/// <summary>
/// A page of the chat list: newest activity first, by position. With no
/// <see cref="AuditSeedCategory"/>, chats whose audit category is Private or
/// CE internal are left out and chats with no category are kept; with one,
/// the list holds the chats of that category, and with
/// <see cref="WhatsAppAuditCategories.All"/> every chat.
/// </summary>
public sealed record WhatsAppChatQuery(
    WhatsAppChatScope Scope,
    string? Search,
    int Skip,
    int Take,
    WhatsAppContactFilter Contact = WhatsAppContactFilter.Any,
    string? AuditSeedCategory = null)
{
    public const int MaximumSearchLength = 100;

    public WhatsAppChatQuery Normalized() => new(
        Scope,
        string.IsNullOrWhiteSpace(Search)
            ? null
            : Search.Trim()[..Math.Min(Search.Trim().Length, MaximumSearchLength)],
        Math.Max(Skip, 0),
        Take <= 0 ? WhatsAppPage.DefaultTake : Math.Min(Take, WhatsAppPage.MaximumTake),
        Contact,
        string.IsNullOrWhiteSpace(AuditSeedCategory) ? null : AuditSeedCategory.Trim());
}

public sealed record WhatsAppChatRow(
    Guid ChatId,
    string Name,
    bool IsGroup,
    int? MemberCount,
    DateTimeOffset? LastActivityUtc,
    int UnreadCount,
    int MessageCount,
    int NeedsCaseCount,
    string? LastMessageText,
    bool? LastMessageFromMe,
    DateTimeOffset? LastMessageAtUtc,
    IReadOnlyList<WhatsAppContactChip> Contacts);

/// <summary>A page of the chat list and how many chats match in all.</summary>
public sealed record WhatsAppChatPage(IReadOnlyList<WhatsAppChatRow> Chats, int Total);

/// <summary>
/// One suggested chat-to-contact link for the <c>/WhatsApp</c> Suggested links
/// view: a chat with two suggestions produces two rows.
/// <see cref="RoleAlreadyConfirmed"/> is true when another contact of the same
/// type is already confirmed to the chat.
/// </summary>
public sealed record WhatsAppSuggestedLinkRow(
    Guid LinkId,
    Guid ChatId,
    string ChatName,
    bool ChatIsGroup,
    Guid OrganizationId,
    string ContactName,
    string ContactRole,
    string EvidenceKind,
    string? EvidenceSummary,
    long Version,
    bool RoleAlreadyConfirmed);

/// <summary>A page of suggested chat-to-contact links and how many match in all.</summary>
public sealed record WhatsAppSuggestedLinkPage(IReadOnlyList<WhatsAppSuggestedLinkRow> Links, int Total);

/// <summary>
/// What the WhatsApp landing page shows as received and linked, over the
/// office's today and the last <see cref="PeriodDays"/> days, today included.
/// A picture counts on the day it was sent, collected or not; a message counts
/// on the day of its latest standing link. Chats left out of the chat list by
/// default are left out here.
/// </summary>
public sealed record WhatsAppOverview(
    bool HasChats,
    WhatsAppOverviewFigure PicturesReceived,
    WhatsAppOverviewFigure MessagesLinked,
    IReadOnlyList<WhatsAppReceivedPictures> LatestPictures,
    IReadOnlyList<WhatsAppLinkedMessages> LatestLinked)
{
    public const int PeriodDays = 7;

    /// <summary>The most sets of pictures listed.</summary>
    public const int MaximumPictureSets = 12;

    /// <summary>The most chat and Case pairs listed.</summary>
    public const int MaximumLinkedRows = 10;

    /// <summary>What the page reads before any chat is known.</summary>
    public static WhatsAppOverview NoChats { get; } = new(false, new(0, 0), new(0, 0), [], []);
}

public sealed record WhatsAppOverviewFigure(int Today, int Period);

/// <summary>One set of received pictures (<see cref="WhatsAppPictureSets"/>), oldest first.</summary>
public sealed record WhatsAppReceivedPictures(IReadOnlyList<WhatsAppMessageRow> Pictures);

/// <summary>
/// The messages of one chat linked to one Case in the period: how many, when
/// the latest was linked, and that message. Where the latest is one of a set of
/// pictures, <see cref="Latest"/> is the set's first and
/// <see cref="LatestPictures"/> how many the set holds; otherwise that is 1.
/// </summary>
public sealed record WhatsAppLinkedMessages(
    Guid CaseId,
    string CaseReference,
    DateTimeOffset LinkedAtUtc,
    int Messages,
    WhatsAppMessageRow Latest,
    int LatestPictures);

/// <summary>
/// A chat as a contact's own page shows it. <see cref="State"/>, the evidence
/// and <see cref="LinkVersion"/> are the link's between the two; all are null
/// where there is none.
/// </summary>
public sealed record WhatsAppContactChat(
    Guid ChatId,
    string Name,
    bool IsGroup,
    int? MemberCount,
    DateTimeOffset? LastActivityUtc,
    string? State,
    string? EvidenceKind,
    string? EvidenceSummary,
    long? LinkVersion)
{
    /// <summary>The most chats one search by name answers.</summary>
    public const int MaximumFound = 15;
}

public sealed record WhatsAppMemberRow(string Jid, string? Name, string? Phone, bool IsAdmin);

public sealed record WhatsAppChatHeader(
    WhatsAppChatRow Chat,
    long Version,
    string? GroupDescription,
    string? AuditSeedCategory,
    bool? AutoIngestImagesOverride,
    IReadOnlyList<WhatsAppMemberRow> Members);

/// <summary>What a contact's feed is narrowed to; every part is optional.</summary>
public sealed record WhatsAppContactFeedFilter(
    DateTimeOffset? SinceUtc,
    string? Text,
    Guid? NotOnCaseId,
    string? Registration = null)
{
    public static WhatsAppContactFeedFilter None { get; } = new(null, null, null);

    /// <summary>
    /// The text and the registration cut to the search length; a blank one is
    /// none. A registration is kept as typed: the store reads it without its
    /// spaces and hyphens, and without regard to case.
    /// </summary>
    public WhatsAppContactFeedFilter Normalized() => this with
    {
        Text = string.IsNullOrWhiteSpace(Text)
            ? null
            : Text.Trim()[..Math.Min(Text.Trim().Length, WhatsAppChatQuery.MaximumSearchLength)],
        Registration = string.IsNullOrWhiteSpace(Registration)
            ? null
            : Registration.Trim()[..Math.Min(Registration.Trim().Length, WhatsAppChatQuery.MaximumSearchLength)]
    };
}

/// <summary>
/// A contact a Case names: its Principal's organisation, its Claim Source or
/// its Repairer. <see cref="Role"/> is the directory's own code: principal,
/// claim_source or repairer.
/// </summary>
public sealed record WhatsAppCaseContact(Guid OrganizationId, string Name, string Role);

/// <summary>A chat and its newest page of messages.</summary>
public sealed record WhatsAppThread(WhatsAppChatHeader Header, IReadOnlyList<WhatsAppThreadMessage> Messages);

/// <summary>
/// A message and the messages sent just before and after it in its chat,
/// oldest first. <see cref="PlateReads"/> holds, per message of the window,
/// the registrations Pegasus's own plate reader read in that message's
/// photographs, as its Image Intake record kept them; it is filled by the
/// window read alone and empty in every other read of the same messages.
/// </summary>
public sealed record WhatsAppMessageWindow(
    Guid ChatId,
    string ChatName,
    Guid TargetMessageId,
    IReadOnlyList<WhatsAppThreadMessage> Messages)
{
    /// <summary>The most messages asked for on either side of the one.</summary>
    public const int MaximumSide = 20;

    public const int DefaultSide = 5;

    /// <summary>
    /// The plate reads of each message's photographs, by message: one entry per
    /// message whose burst settled into Image Intake and was read. Nothing here
    /// names a Case; a registration is a term to search Cases with.
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppPlateRead>> PlateReads { get; init; } =
        new Dictionary<Guid, IReadOnlyList<WhatsAppPlateRead>>();

    public static int NormalizedSide(int? side) =>
        side is null ? DefaultSide : Math.Clamp(side.Value, 0, MaximumSide);
}

/// <summary>
/// One plate reading Pegasus's own reader recorded for a photograph: the
/// registration it suggested (null when it read none), its confidence, the
/// reader's outcome and whether staff confirmed or dismissed it.
/// </summary>
public sealed record WhatsAppPlateRead(
    string? Registration,
    double? Confidence,
    string Outcome,
    string Disposition);

/// <summary>Where a message's kept file is, for opening it.</summary>
public sealed record WhatsAppMediaReference(string StorageKey, string? MimeType, string? FileName);

/// <summary>A message's file, as it is opened.</summary>
public sealed record WhatsAppMediaFile(ReadOnlyMemory<byte> Content, string ContentType, string? FileName);

/// <summary>What the Case page and the WhatsApp page read. Reads change nothing.</summary>
/// <summary>The message identity and chat used to validate a viewer selection.</summary>
public sealed record WhatsAppActionTarget(Guid MessageId, Guid ChatId);

public sealed record WhatsAppCaseTarget(Guid CaseId, string Reference);

public interface IWhatsAppReads
{
    /// <summary>Find a Case or Triage Case by its own exact reference.</summary>
    Task<WhatsAppCaseTarget?> FindCaseByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Read selected message identities and chats in one bounded read.</summary>
    Task<IReadOnlyList<WhatsAppActionTarget>> ReadActionTargetsAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>How many messages stand linked to the Case.</summary>
    Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>The contacts the Case names that have a confirmed chat, Principal first, then Claim Source, then Repairer; none for an unknown Case.</summary>
    Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>The messages that stand linked to the Case.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
        Guid caseId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>Every message of the chats confirmed to the contact, linked to a Case or not, narrowed by the filter.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppContactFeedFilter filter,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>
    /// The receipts of the page's outbound messages and each page chat's
    /// confirmed contacts, for what a Case shows beside its messages; an
    /// empty page reads nothing.
    /// </summary>
    Task<WhatsAppPageDetails> ReadPageDetailsAsync(
        IReadOnlyList<WhatsAppMessageRow> page,
        CancellationToken cancellationToken);

    /// <summary>The kept file of a message that is not revoked, or null when it has none.</summary>
    Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>The small JPEG a message that is not revoked carries, or null when it has none.</summary>
    Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken);

    Task<WhatsAppChatPage> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken);

    /// <summary>How many chats match the query's filters, read without their page.</summary>
    Task<int> CountChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// One page of suggested chat-to-contact links across the filtered chats
    /// (including chats already confirmed to another contact type), ordered
    /// strongest evidence first by <see cref="WhatsAppLinkEvidence.ViewRank"/>.
    /// </summary>
    Task<WhatsAppSuggestedLinkPage> ListSuggestedLinksAsync(
        WhatsAppChatQuery query,
        CancellationToken cancellationToken);

    /// <summary>
    /// What was received and linked since <paramref name="periodStartUtc"/>,
    /// and of that since <paramref name="todayStartUtc"/>, with the latest of each.
    /// </summary>
    Task<WhatsAppOverview> ReadOverviewAsync(
        DateTimeOffset todayStartUtc,
        DateTimeOffset periodStartUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// The chats confirmed to the contact, newest activity first, then those
    /// suggested for it, the best evidence first.
    /// </summary>
    Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Chats whose name holds the text and that are not confirmed to the
    /// contact, newest activity first, each with its link to the contact when
    /// it has one. A chat the audit called private or CE internal is left out.
    /// </summary>
    Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
        Guid organizationId,
        string text,
        CancellationToken cancellationToken);

    /// <summary>How many chats are confirmed to each of the contacts; a contact with none is absent.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
        IReadOnlyList<Guid> organizationIds,
        CancellationToken cancellationToken);

    /// <summary>The chat's header, or null when there is no such chat.</summary>
    Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken);

    /// <summary>
    /// The message and up to <paramref name="before"/> messages before it and
    /// <paramref name="after"/> after it in its chat, or null when there is no
    /// such message.
    /// </summary>
    Task<WhatsAppMessageWindow?> ReadWindowAsync(
        Guid messageId,
        int before,
        int after,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
        Guid chatId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>
    /// The undecided messages of every chat the chat list shows by default,
    /// newest first and after the page's position: not revoked, undecided and
    /// with no Case link in any state, of a type a Case can be about,
    /// retained at or before <paramref name="notRetainedAfterUtc"/>, and, for
    /// a photograph, with its burst set aside or its intake finished. Nothing
    /// among them is still settling; whether the automatic association has
    /// linked what it can is not known here, and a write asks it again. A
    /// message decided by staff is not among them.
    /// </summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListUndecidedAsync(
        WhatsAppPage page,
        DateTimeOffset notRetainedAfterUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// The messages, of a type a Case can be about, of every chat the chat list
    /// shows by default that Pegasus kept after <paramref name="retainedAfterUtc"/>
    /// and, when it is given, at or before <paramref name="retainedUntilUtc"/>:
    /// newest first by sent time and after the page's position.
    /// </summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListRetainedAsync(
        WhatsAppPage page,
        DateTimeOffset retainedAfterUtc,
        DateTimeOffset? retainedUntilUtc,
        CancellationToken cancellationToken);

    /// <summary>Messages, newest first, whose text, caption or file name holds the text.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
        string text,
        WhatsAppPage page,
        CancellationToken cancellationToken);
}

/// <summary>The chats and threads of the WhatsApp page, and a contact's own chats.</summary>
public sealed class ReadWhatsAppChats(IWhatsAppReads reads)
{
    public Task<WhatsAppCaseTarget?> CaseByReferenceAsync(ActionActor actor, string reference, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.FindCaseByReferenceAsync(reference.Trim(), cancellationToken);
    }

    public Task<IReadOnlyList<WhatsAppActionTarget>> ActionTargetsAsync(
        ActionActor actor, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.ReadActionTargetsAsync(messageIds, cancellationToken);
    }

    public Task<WhatsAppChatPage> ListAsync(
        ActionActor actor, WhatsAppChatQuery? query, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.ListChatsAsync(
            (query ?? new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, WhatsAppPage.DefaultTake)).Normalized(),
            cancellationToken);
    }

    /// <summary>How many chats match the query's filters, under the chat list's rules, without their page.</summary>
    public Task<int> CountChatsAsync(ActionActor actor, WhatsAppChatQuery? query, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.CountChatsAsync(
            (query ?? new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, WhatsAppPage.DefaultTake)).Normalized(),
            cancellationToken);
    }

    /// <summary>
    /// One page of suggested chat-to-contact links, one row per suggestion,
    /// strongest evidence first, under the chat list's filters.
    /// </summary>
    public Task<WhatsAppSuggestedLinkPage> ListSuggestedLinksAsync(
        ActionActor actor, WhatsAppChatQuery? query, CancellationToken cancellationToken)
    {
        Authorize(actor);
        var normalized = (query ?? new WhatsAppChatQuery(WhatsAppChatScope.SuggestedLinks, null, 0, WhatsAppPage.DefaultTake))
            .Normalized() with { Scope = WhatsAppChatScope.SuggestedLinks };
        return reads.ListSuggestedLinksAsync(normalized, cancellationToken);
    }

    /// <summary>What the landing page shows as received and linked, in office days.</summary>
    public Task<WhatsAppOverview> OverviewAsync(
        ActionActor actor, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        Authorize(actor);
        var today = LondonCalendar.DateAt(nowUtc);
        return reads.ReadOverviewAsync(
            LondonCalendar.StartOfDay(today),
            LondonCalendar.StartOfDay(today.AddDays(1 - WhatsAppOverview.PeriodDays)),
            cancellationToken);
    }

    /// <summary>The chat and its newest page of messages, or null when there is no such chat.</summary>
    public async Task<WhatsAppThread?> ThreadAsync(
        ActionActor actor, Guid chatId, WhatsAppPage? page, CancellationToken cancellationToken)
    {
        Authorize(actor);
        if (chatId == Guid.Empty)
        {
            throw new ArgumentException("A chat is needed.");
        }

        var header = await reads.ReadChatAsync(chatId, cancellationToken);
        return header is null
            ? null
            : new WhatsAppThread(
                header,
                await reads.ListThreadAsync(chatId, (page ?? WhatsAppPage.Newest).Normalized(), cancellationToken));
    }

    /// <summary>The chats confirmed to the contact, then those suggested for it.</summary>
    public Task<IReadOnlyList<WhatsAppContactChat>> ForContactAsync(
        ActionActor actor, Guid organizationId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireContact(organizationId);
        return reads.ListContactChatsAsync(organizationId, cancellationToken);
    }

    /// <summary>The chats, by name, that may be linked to the contact; a blank name finds none.</summary>
    public Task<IReadOnlyList<WhatsAppContactChat>> FindForContactAsync(
        ActionActor actor, Guid organizationId, string? text, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireContact(organizationId);
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length == 0
            ? Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([])
            : reads.FindChatsForContactAsync(
                organizationId,
                trimmed[..Math.Min(trimmed.Length, WhatsAppChatQuery.MaximumSearchLength)],
                cancellationToken);
    }

    /// <summary>How many chats are confirmed to each of the contacts; a contact with none is absent.</summary>
    public Task<IReadOnlyDictionary<Guid, int>> CountConfirmedAsync(
        ActionActor actor, IReadOnlyList<Guid> organizationIds, CancellationToken cancellationToken)
    {
        Authorize(actor);
        ArgumentNullException.ThrowIfNull(organizationIds);
        return organizationIds.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>())
            : reads.CountConfirmedChatsAsync(organizationIds, cancellationToken);
    }

    /// <summary>The message and the messages around it in its chat, or null when there is no such message.</summary>
    public Task<WhatsAppMessageWindow?> WindowAsync(
        ActionActor actor, Guid messageId, int? before, int? after, CancellationToken cancellationToken)
    {
        Authorize(actor);
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A message is needed.");
        }

        return reads.ReadWindowAsync(
            messageId,
            WhatsAppMessageWindow.NormalizedSide(before),
            WhatsAppMessageWindow.NormalizedSide(after),
            cancellationToken);
    }

    /// <summary>Messages that hold the text; a blank text finds none.</summary>
    public Task<IReadOnlyList<WhatsAppMessageRow>> SearchAsync(
        ActionActor actor, string? text, WhatsAppPage? page, CancellationToken cancellationToken)
    {
        Authorize(actor);
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length == 0
            ? Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([])
            : reads.SearchMessagesAsync(
                trimmed[..Math.Min(trimmed.Length, WhatsAppChatQuery.MaximumSearchLength)],
                (page ?? WhatsAppPage.Newest).Normalized(),
                cancellationToken);
    }

    /// <summary>
    /// The undecided messages the chat list shows, newest first, that nothing
    /// is still settling for: those retained <see cref="WhatsAppBurstIntake.FileWait"/>
    /// (the longest a burst waits for a file) and
    /// <see cref="WhatsAppCaseAssociationPolicy.RecentWindowOverlap"/> before
    /// <paramref name="nowUtc"/>, so no burst of the listing is still settling.
    /// Whether the automatic association has since linked what it can is left
    /// to the write, which asks the rule again.
    /// </summary>
    public Task<IReadOnlyList<WhatsAppMessageRow>> UndecidedAsync(
        ActionActor actor, WhatsAppPage? page, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.ListUndecidedAsync(
            (page ?? WhatsAppPage.Newest).Normalized() with { MessageFilter = null },
            nowUtc - WhatsAppBurstIntake.FileWait - WhatsAppCaseAssociationPolicy.RecentWindowOverlap,
            cancellationToken);
    }

    /// <summary>
    /// The messages Pegasus kept after <paramref name="retainedAfterUtc"/> and,
    /// when it is given, at or before <paramref name="retainedUntilUtc"/>, in
    /// every chat the chat list shows, newest first by sent time. A message a
    /// reader delivered late is among those of the time it was kept.
    /// </summary>
    public Task<IReadOnlyList<WhatsAppMessageRow>> RetainedAsync(
        ActionActor actor,
        WhatsAppPage? page,
        DateTimeOffset retainedAfterUtc,
        DateTimeOffset? retainedUntilUtc,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.ListRetainedAsync(
            (page ?? WhatsAppPage.Newest).Normalized(),
            retainedAfterUtc,
            retainedUntilUtc,
            cancellationToken);
    }

    /// <summary>
    /// How long before now a message must have been retained to be offered
    /// after the rule: the longest a burst waits for a file, and the rule's
    /// own look-back.
    /// </summary>
    public static TimeSpan YieldToAssociationFor => WhatsAppBurstIntake.FileWait + WhatsAppCaseAssociationPolicy.RecentWindowOverlap;

    private static void RequireContact(Guid organizationId)
    {
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("A contact is needed.");
        }
    }

    private static void Authorize(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }
}

/// <summary>
/// The WhatsApp messages on a Case's page: the ones linked to it, and, for
/// one of its contacts, everything that contact's chats said.
/// </summary>
public sealed class ReadCaseWhatsApp(IWhatsAppReads reads)
{
    public Task<int> CountAsync(ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.CountForCaseAsync(caseId, cancellationToken);
    }

    public Task<IReadOnlyList<WhatsAppMessageRow>> LinkedAsync(
        ActionActor actor,
        Guid caseId,
        WhatsAppPage? page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.ListForCaseAsync(caseId, (page ?? WhatsAppPage.Newest).Normalized(), cancellationToken);
    }

    /// <summary>The contacts the Case names that have a confirmed chat: whose feeds the Case can read.</summary>
    public Task<IReadOnlyList<WhatsAppCaseContact>> ContactsAsync(
        ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.ListCaseContactsAsync(caseId, cancellationToken);
    }

    public Task<IReadOnlyList<WhatsAppMessageRow>> FromContactAsync(
        ActionActor actor,
        Guid organizationId,
        WhatsAppContactFeedFilter? filter,
        WhatsAppPage? page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(organizationId, "contact");
        return reads.ListFromContactAsync(
            organizationId,
            (filter ?? WhatsAppContactFeedFilter.None).Normalized(),
            (page ?? WhatsAppPage.Newest).Normalized(),
            cancellationToken);
    }

    /// <summary>What the page shows beside its messages; nothing is read for an empty page.</summary>
    public Task<WhatsAppPageDetails> DetailsAsync(
        ActionActor actor,
        IReadOnlyList<WhatsAppMessageRow> page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        ArgumentNullException.ThrowIfNull(page);
        return reads.ReadPageDetailsAsync(page, cancellationToken);
    }

    private static void Authorize(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }

    private static void RequireId(Guid id, string what)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException($"A {what} is needed.");
        }
    }
}

/// <summary>Opens the file Pegasus keeps for a message, or the small picture the message itself carries.</summary>
public sealed class ReadWhatsAppMedia(IWhatsAppReads reads, IWhatsAppMediaStaging staging)
{
    public const string FallbackContentType = "application/octet-stream";

    /// <summary>The file, or null when the message has none kept (or is revoked, or the file is gone).</summary>
    public async Task<WhatsAppMediaFile?> ExecuteAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        Authorize(actor, messageId);
        var reference = await reads.FindMediaAsync(messageId, cancellationToken);
        if (reference is null)
        {
            return null;
        }

        var content = await staging.ReadAsync(reference.StorageKey, cancellationToken);
        return content is { } bytes
            ? new WhatsAppMediaFile(
                bytes,
                string.IsNullOrWhiteSpace(reference.MimeType) ? FallbackContentType : reference.MimeType,
                reference.FileName)
            : null;
    }

    /// <summary>The small picture, or null when the message carries none (or is revoked).</summary>
    public async Task<WhatsAppMediaFile?> ThumbnailAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        Authorize(actor, messageId);
        return await reads.FindThumbnailAsync(messageId, cancellationToken) is { } content
            ? new WhatsAppMediaFile(content, "image/jpeg", null)
            : null;
    }

    private static void Authorize(ActionActor actor, Guid messageId)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A message is needed.");
        }
    }
}
