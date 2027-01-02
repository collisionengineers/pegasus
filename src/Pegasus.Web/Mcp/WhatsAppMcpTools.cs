using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Documents;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

/// <summary>Where the next page of messages starts: after this time and id, going back.</summary>
internal sealed record WhatsAppCursorToolItem(DateTimeOffset BeforeUtc, Guid BeforeId);

internal sealed record WhatsAppReaderStatusToolItem(
    string ReaderId,
    string Label,
    string? HostMachineName,
    [property: Description("How this reader reports: Current, Partial (silent for five minutes, WhatsApp closed, or store not updating), Failed (it reports faults), or Configured (never reported).")] string Bridge,
    string Reason,
    DateTimeOffset? LastHeartbeatUtc,
    DateTimeOffset? LastSuccessfulBatchUtc,
    DateTimeOffset? LastWalWriteUtc,
    DateTimeOffset? LastStoreActivityUtc,
    string? LastFailureCode,
    bool? WhatsAppRunning,
    int? LoadedKeyCount,
    bool? StoreResetDetected);

internal sealed record WhatsAppStatusToolResult(
    [property: Description("Overall WhatsApp reader state: Current when any configured reader is current, otherwise Failed, Partial, or Configured.")] string Bridge,
    DateTimeOffset? LastHeartbeatUtc,
    DateTimeOffset? LastSuccessfulBatchUtc,
    string? LastFailureCode,
    bool? WhatsAppRunning,
    int? LoadedKeyCount,
    [property: Description("How many days a message linked to no Case is kept.")] int RetentionDays,
    [property: Description("Chats the office PC reports unread messages in, or marked unread.")] int UnreadChats,
    [property: Description("Chats with a message that is not revoked and has no Case link in any state.")] int ChatsNeedingCase,
    DateTimeOffset? LastWalWriteUtc,
    [property: Description("Every configured reader, including readers that have never reported, with its own state and store-activity timestamps.")] IReadOnlyList<WhatsAppReaderStatusToolItem> Readers);

internal sealed record WhatsAppChatListToolResult(
    IReadOnlyList<WhatsAppChatRow> Chats,
    [property: Description("How many chats match in all.")] int Total,
    int Skip);

internal sealed record WhatsAppChatToolResult(
    WhatsAppChatHeader Chat,
    [property: Description("Newest first.")] IReadOnlyList<WhatsAppThreadMessage> Messages,
    WhatsAppCursorToolItem? Next);

internal sealed record WhatsAppMessageListToolResult(
    [property: Description("Newest first.")] IReadOnlyList<WhatsAppMessageRow> Messages,
    WhatsAppCursorToolItem? Next);

internal sealed record WhatsAppMediaToolResult(
    Guid MessageId,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256,
    bool ContentIncluded,
    string? Notice,
    string CorrelationId);

internal sealed record WhatsAppLinkToolResult(
    Guid CaseId,
    int Linked,
    int AlreadyLinked,
    [property: Description("The follow-on asked for: file_image, file_document, chase or query; null when none was.")] string? FollowOn,
    [property: Description("file_image or file_document: the Case file the message's file became.")] Guid? DocumentOccurrenceId,
    [property: Description("file_image or file_document: true when the file was filed before and nothing was added. chase or query: true when the message's link already records one and nothing was added.")] bool? AlreadyDone,
    [property: Description("query: the query the Case opened.")] Guid? QueryId,
    string OperationKey,
    [property: Description("With eligibleOnly: how many messages were left as ineligible.")] int Left = 0,
    [property: Description("Each message's outcome, in the order given: linked, already_linked, stands_linked, was_unlinked, decided, revoked, changed, hidden_chat, rule_points_elsewhere, burst_pending, ineligible_type or not_found. Filled for every link; decided, changed, hidden_chat, rule_points_elsewhere, burst_pending, ineligible_type and not_found arise with eligibleOnly.")] IReadOnlyList<WhatsAppLinkedMessageToolItem>? Messages = null,
    bool ImageAlreadyHeld = false,
    bool IsReplay = false);

/// <summary>One message's outcome in a link, as the tool reports it.</summary>
internal sealed record WhatsAppLinkedMessageToolItem(Guid MessageId, string Outcome);

/// <summary>The version of one message as the caller read it, for a write that acts only on what it read.</summary>
internal sealed record WhatsAppExpectedVersionToolInput(
    Guid MessageId,
    [property: Description("The message's version as its row gave it.")] long Version);

internal sealed record WhatsAppUnlinkToolResult(Guid CaseId, Guid MessageId, bool Replayed, string OperationKey);

internal sealed record WhatsAppMarkedToolItem(
    Guid MessageId,
    [property: Description("marked, already_marked, already_decided (another decision stands and is never overwritten), stands_linked (linked to a Case, so not chatter) or not_found; with eligibleOnly also was_unlinked (a link of it was ended), revoked, changed (not at the version read), hidden_chat (a chat the chat list hides), rule_points_elsewhere (the automatic association is about to link it to a Case), burst_pending (a photograph whose burst or intake record is not finished) or ineligible_type (a type that carries nothing a Case can be about).")] string Outcome);

internal sealed record WhatsAppMarkToolResult(
    IReadOnlyList<WhatsAppMarkedToolItem> Messages,
    int Marked,
    string OperationKey);

internal sealed record WhatsAppChatCategoryToolResult(
    Guid ChatId,
    [property: Description("The chat's category now: Business, CE internal or Private.")] string? Category,
    [property: Description("The chat's version now; give it as expectedVersion on the next change of this chat.")] long Version,
    [property: Description("True when this call repeated one already recorded under its operation key.")] bool IsReplay,
    string OperationKey);

/// <summary>
/// The WhatsApp messages Pegasus keeps, for the Automation Actor and a
/// member of staff signed in from Pegasus Desktop: the same Core reads and
/// commands the Case page and the WhatsApp page use, under
/// <c>automation.whatsapp</c>. There is no tool that sends a WhatsApp message.
/// </summary>
[McpServerToolType]
internal sealed class WhatsAppMcpTools(
    ReadWhatsAppChats chats,
    ReadCaseWhatsApp caseReads,
    ReadWhatsAppMedia mediaReads,
    IWhatsAppStore store,
    IWhatsAppReaderComparison comparison,
    LinkWhatsAppMessagesToCase linkMessages,
    IWhatsAppCaseActionLinks caseActionLinks,
    ICaseWorkflowQueries workflowQueries,
    UnlinkWhatsAppMessageFromCase unlinkMessage,
    FileWhatsAppMediaToCase fileMedia,
    RecordWhatsAppCaseChase recordCaseChase,
    OpenWhatsAppCaseQuery openCaseQuery,
    MarkWhatsAppMessagesNoCase markNoCase,
    SetWhatsAppChatCategory setChatCategory,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases,
    AutomationMcpOptions options,
    IWhatsAppBridgeStates? bridge = null,
    WhatsAppReaderDirectory? readers = null)
{
    /// <summary>The audit resource of a call that is about no one record.</summary>
    private const string AllMessages = "whatsapp";

    /// <summary>
    /// A WhatsApp write's key, at most this long: Pegasus adds a message's id
    /// or a follow-on's name to it.
    /// </summary>
    private const int MaximumLinkKeyLength = 50;

    private const string CursorText = "With beforeId: only messages sent before this time (the previous page's next.beforeUtc); omit both for the newest.";

    private const string CursorIdText = "With beforeUtc: the previous page's next.beforeId.";

    [McpServerTool(
        Name = "pegasus_whatsapp_status",
        Title = "WhatsApp status",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("How WhatsApp stands in Pegasus: whether the office PC's reader is current, when it last reported and last sent messages, whether it reports faults, how many days an unlinked message is kept, and how many chats are unread or hold a message that needs a Case. Chats the audit marked Private or CE internal are not counted.")]
    public async Task<WhatsAppStatusToolResult> StatusAsync(CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_status",
            AllMessages,
            async context =>
            {
                var nowUtc = timeProvider.GetUtcNow();
                IReadOnlyList<WhatsAppBridgeState> recorded = bridge is null ? [] : await bridge.ListAsync(cancellationToken);
                IReadOnlyList<string> configuredIds = readers?.ReaderIds ?? [];
                IReadOnlyList<WhatsAppReaderHealthEntry> resolved = bridge is null && configuredIds.Count == 0
                    ? []
                    : WhatsAppBridgeHealthPolicy.ResolveReaders(configuredIds, recorded, nowUtc);
                var primary = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(resolved);
                var state = primary?.State;
                var readerItems = resolved
                    .Select(entry => new WhatsAppReaderStatusToolItem(
                        entry.ReaderId,
                        entry.Label,
                        entry.State?.Report.HostMachineName,
                        entry.Assessment.State.ToString(),
                        entry.Assessment.Reason.ToString(),
                        entry.State?.LastHeartbeatUtc,
                        entry.State?.LastSuccessfulBatchUtc,
                        entry.State?.Report.LastWalWriteUtc,
                        entry.Assessment.LastStoreActivityUtc,
                        entry.State?.LastFailureCode ?? entry.Assessment.FailureCode,
                        entry.State?.Report.WhatsAppProcessRunning,
                        entry.State?.Report.LoadedKeyCount,
                        entry.State?.Report.StoreResetDetected))
                    .ToList();
                var unread = await chats.ListAsync(
                    context.Actor, new(WhatsAppChatScope.Unread, null, 0, 1), cancellationToken);
                var needsCase = await chats.ListAsync(
                    context.Actor, new(WhatsAppChatScope.NeedsCase, null, 0, 1), cancellationToken);
                return new WhatsAppStatusToolResult(
                    (primary?.Assessment.State ?? ServiceHealthState.Configured).ToString(),
                    state?.LastHeartbeatUtc,
                    state?.LastSuccessfulBatchUtc,
                    state?.LastFailureCode ?? primary?.Assessment.FailureCode,
                    state?.Report.WhatsAppProcessRunning,
                    state?.Report.LoadedKeyCount,
                    await store.GetRetentionDaysAsync(cancellationToken),
                    unread.Total,
                    needsCase.Total,
                    state?.Report.LastWalWriteUtc,
                    readerItems);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_reader_comparison",
        Title = "Compare WhatsApp readers",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Compares items first observed by the selected readers in the common window. Media PUT counts and bytes cover all retained observations, including retries.")]
    public Task<WhatsAppReaderComparison> CompareReadersAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        string[] readerIds,
        CancellationToken cancellationToken = default)
    {
        return auditor.CallAsync("pegasus_whatsapp_reader_comparison", AllMessages,
            _ => comparison.ReadAsync(fromUtc, untilUtc, readerIds, cancellationToken), cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_chat_list",
        Title = "List WhatsApp chats",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the synced WhatsApp chats and groups, newest activity first, with each chat's unread count, how many of its messages need a Case, its last message and the contacts linked to it. Private and CE internal chats are left out unless category asks for them.")]
    public async Task<WhatsAppChatListToolResult> ListChatsAsync(
        [Description("Which chats: All (default), Groups, Direct, SuggestedLinks (a contact is suggested), NeedsCase (a message has no Case link in any state) or Unread.")] string? scope = null,
        [Description("Only chats whose name, phone number (its members' included), suggested or confirmed contact's name, or a kept message's words, caption, file name or recorded registrations hold this text (at most 100 characters).")] string? query = null,
        [Description("Which contact a chat has: Any (default), Principal, ClaimSource or Repairer (confirmed), Suggested (suggested and none confirmed) or NoContact.")] string? contact = null,
        [Description("The category: Business, CE internal, Private, or All for every chat; omitted, Private and CE internal chats are left out.")] string? category = null,
        [Description("How many chats to skip; omit for the first page.")] int skip = 0,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_chat_list",
            AllMessages,
            async context =>
            {
                var parsedScope = string.IsNullOrWhiteSpace(scope)
                    ? WhatsAppChatScope.All
                    : AutomationMcpErrors.ParseName<WhatsAppChatScope>(
                        scope, "The scope must be one of: All, Groups, Direct, SuggestedLinks, NeedsCase, Unread.");
                var parsedContact = string.IsNullOrWhiteSpace(contact)
                    ? WhatsAppContactFilter.Any
                    : AutomationMcpErrors.ParseName<WhatsAppContactFilter>(
                        contact, "The contact must be one of: Any, Principal, ClaimSource, Repairer, Suggested, NoContact.");
                var parsedCategory = ParseCategory(category);
                var page = await chats.ListAsync(
                    context.Actor,
                    new(parsedScope, query, skip, take, parsedContact, parsedCategory),
                    cancellationToken);
                return new WhatsAppChatListToolResult(page.Chats, page.Total, Math.Max(skip, 0));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_chat_get",
        Title = "Get a WhatsApp chat",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One WhatsApp chat: its version, name, group description, members (names, phone numbers, admins), category, linked contacts and counts, and a page of its messages, newest first, each with its Case links, reactions and, for a message the office PC sent, who has received and read it.")]
    public async Task<WhatsAppChatToolResult> GetChatAsync(
        [Description("The chat's identifier, from pegasus_whatsapp_chat_list.")] Guid chatId,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_chat_get",
            AutomationMcpAuditor.Resource(chatId),
            async context =>
            {
                AutomationMcpErrors.RequireId(chatId, "chat identifier");
                var page = PageOf(beforeUtc, beforeId, take);
                var thread = await chats.ThreadAsync(context.Actor, chatId, page, cancellationToken)
                    ?? throw new McpException("The chat was not found.");
                return new WhatsAppChatToolResult(
                    thread.Header,
                    thread.Messages,
                    NextOf(thread.Messages.Select(item => item.Message).ToList(), page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_message_list",
        Title = "List WhatsApp messages",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists WhatsApp messages, newest first, in exactly one of five ways: a chat's own messages (chatId); the messages linked to a Case (caseId); everything the chats confirmed to one contact said (contactOrganizationId, a Principal, Claim Source or Repairer, from pegasus_case_get or pegasus_directory_search), optionally narrowed by sinceUtc, text, registration or notOnCaseId; (undecidedOnly, alone) the undecided messages of every chat the chat list shows that nothing is still settling for, with none of the three identifiers; or (retainedAfterUtc, alone or with retainedUntilUtc) the messages Pegasus kept in that window, in every chat the chat list shows, of a type a Case can be about. Every way but undecidedOnly can be narrowed by direction, unreadOnly, hasMedia and untilUtc. Each message carries when it was sent (timestampUtc) and when Pegasus kept it (retainedAtUtc, which can be later), its type, text, caption, file facts, any registrations read from it, its Case links, whether it is undecided or marked as needing no Case or as a pre-Pegasus job (decision) and the version a write may expect.")]
    public async Task<WhatsAppMessageListToolResult> ListMessagesAsync(
        [Description("A chat's identifier: its own messages.")] Guid? chatId = null,
        [Description("A Case's identifier: the messages linked to it.")] Guid? caseId = null,
        [Description("A contact's organisation identifier: everything its confirmed chats said, linked to a Case or not.")] Guid? contactOrganizationId = null,
        [Description("With contactOrganizationId: only messages sent at or after this time.")] DateTimeOffset? sinceUtc = null,
        [Description("With contactOrganizationId: only messages whose text, caption or file name holds this text (at most 100 characters).")] string? text = null,
        [Description("With contactOrganizationId: only messages that name this vehicle registration, as read from the message or the one it quotes; spaces, hyphens and case are ignored.")] string? registration = null,
        [Description("With contactOrganizationId: leave out messages already linked to this Case.")] Guid? notOnCaseId = null,
        [Description("Alone: the undecided messages nothing is still settling for, across every chat the chat list shows by default, newest first: not revoked, undecided, no Case link in any state, of a type a Case can be about, retained more than an hour and three minutes ago (the longest a burst waits for a file, and the rule's look-back, so no burst among them is still settling), and, for a photograph, its burst set aside or its intake finished (no record awaiting a Case, no open Unidentified item, every intake work item completed or failed for good). This does not say the automatic association has linked what it can: a write with eligibleOnly asks the rule again. Give none of chatId, caseId, contactOrganizationId and retainedAfterUtc with it.")] bool undecidedOnly = false,
        [Description("Alone: the messages Pegasus kept after this time (exclusive), of a type a Case can be about, across every chat the chat list shows by default, newest first by when they were sent. When Pegasus kept a message can be later than when it was sent. Give none of chatId, caseId, contactOrganizationId and undecidedOnly with it.")] DateTimeOffset? retainedAfterUtc = null,
        [Description("With retainedAfterUtc: only messages Pegasus kept at or before this time (inclusive).")] DateTimeOffset? retainedUntilUtc = null,
        [Description("Direction: inbound or outbound. Outbound includes configured own-number senders.")] string? direction = null,
        [Description("Only messages the reader reports unread in the chat.")] bool unreadOnly = false,
        [Description("True for messages carrying file metadata, false for messages without it; independent of whether the file is kept.")] bool? hasMedia = null,
        [Description("Only messages sent before this time (exclusive).")] DateTimeOffset? untilUtc = null,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_message_list",
            AllMessages,
            async context =>
            {
                var modes = new[] { chatId is not null, caseId is not null, contactOrganizationId is not null }
                    .Count(chosen => chosen);
                if (undecidedOnly)
                {
                    if (modes != 0 || retainedAfterUtc is not null)
                    {
                        throw new McpException("undecidedOnly stands alone: give none of chatId, caseId, contactOrganizationId and retainedAfterUtc with it.");
                    }
                }
                else if (modes + (retainedAfterUtc is not null ? 1 : 0) != 1)
                {
                    throw new McpException("Give exactly one of chatId, caseId and contactOrganizationId, or undecidedOnly or retainedAfterUtc alone.");
                }

                var incompatibleFilter = contactOrganizationId is null
                    ? sinceUtc is not null ? "sinceUtc"
                    : text is not null ? "text"
                    : registration is not null ? "registration"
                    : notOnCaseId is not null ? "notOnCaseId"
                    : null
                    : null;
                incompatibleFilter ??= retainedAfterUtc is null && retainedUntilUtc is not null
                    ? "retainedUntilUtc"
                    : null;
                incompatibleFilter ??= undecidedOnly
                    ? direction is not null ? "direction"
                    : unreadOnly ? "unreadOnly"
                    : hasMedia is not null ? "hasMedia"
                    : untilUtc is not null ? "untilUtc"
                    : null
                    : null;
                if (incompatibleFilter is not null)
                {
                    throw new McpProtocolException($"{incompatibleFilter} does not apply to this request.", McpErrorCode.InvalidParams);
                }

                if (retainedAfterUtc >= retainedUntilUtc)
                {
                    throw new McpException("retainedAfterUtc must be earlier than retainedUntilUtc.");
                }

                var parsedDirection = direction switch
                {
                    null => (WhatsAppMessageDirection?)null,
                    "inbound" => WhatsAppMessageDirection.Inbound,
                    "outbound" => WhatsAppMessageDirection.Outbound,
                    _ => throw new McpProtocolException("direction must be inbound or outbound.", McpErrorCode.InvalidParams)
                };
                var page = PageOf(beforeUtc, beforeId, take);
                if (!undecidedOnly)
                {
                    page = page with { MessageFilter = new(parsedDirection, unreadOnly, untilUtc, hasMedia) };
                }
                IReadOnlyList<WhatsAppMessageRow> rows;
                if (undecidedOnly)
                {
                    rows = await chats.UndecidedAsync(context.Actor, page, timeProvider.GetUtcNow(), cancellationToken);
                }
                else if (retainedAfterUtc is { } retainedAfter)
                {
                    rows = await chats.RetainedAsync(
                        context.Actor, page, retainedAfter, retainedUntilUtc, cancellationToken);
                }
                else if (chatId is { } chat)
                {
                    var thread = await chats.ThreadAsync(
                        context.Actor, AutomationMcpErrors.RequireId(chat, "chat identifier"), page, cancellationToken)
                        ?? throw new McpException("The chat was not found.");
                    rows = [.. thread.Messages.Select(item => item.Message)];
                }
                else if (caseId is { } kase)
                {
                    rows = await caseReads.LinkedAsync(
                        context.Actor, AutomationMcpErrors.RequireId(kase, "case identifier"), page, cancellationToken);
                }
                else
                {
                    rows = await caseReads.FromContactAsync(
                        context.Actor,
                        AutomationMcpErrors.RequireId(contactOrganizationId!.Value, "contact identifier"),
                        new WhatsAppContactFeedFilter(sinceUtc, text, notOnCaseId, registration),
                        page,
                        cancellationToken);
                }

                return new WhatsAppMessageListToolResult(rows, NextOf(rows, page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_message_window",
        Title = "Read around a WhatsApp message",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One WhatsApp message and the messages sent just before and after it in the same chat, oldest first, as a person would read the conversation: each with its quoted text, reactions, Case links, whether it is undecided or marked (decision), the version a write may expect, and, for a message the office PC sent, who has received and read it. plateReads holds, per message, the registrations Pegasus's own plate reader read in that message's photographs, as its Image Intake record kept them; it names no Case.")]
    public async Task<WhatsAppMessageWindow> MessageWindowAsync(
        [Description("The message's identifier, from any other WhatsApp tool.")] Guid messageId,
        [Description("How many messages before it, 0 to 20; omit for 5.")] int? before = null,
        [Description("How many messages after it, 0 to 20; omit for 5.")] int? after = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_message_window",
            AutomationMcpAuditor.Resource(messageId),
            async context =>
            {
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                return await chats.WindowAsync(context.Actor, messageId, before, after, cancellationToken)
                    ?? throw new McpException("The message was not found.");
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_search",
        Title = "Search WhatsApp messages",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Searches every retained WhatsApp message, newest first, for the text in its body, caption or file name (at most 100 characters; a blank text finds nothing). To find a vehicle registration, use pegasus_whatsapp_message_list with a contact and registration.")]
    public async Task<WhatsAppMessageListToolResult> SearchAsync(
        [Description("The text to find.")] string text,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_search",
            AllMessages,
            async context =>
            {
                var page = PageOf(beforeUtc, beforeId, take);
                var rows = await chats.SearchAsync(context.Actor, text, page, cancellationToken);
                return new WhatsAppMessageListToolResult(rows, NextOf(rows, page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_media_download",
        Title = "Download a WhatsApp file",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Returns the file Pegasus keeps for a WhatsApp message as native content: an image as a JPEG image block re-encoded to fit maxInlineBytes, a PDF as its page text, a small text file as text; any other file as metadata only. Every result carries the file name, media type, size and SHA-256. A message whose file Pegasus does not hold, or that was revoked, has none.")]
    public async Task<CallToolResult> DownloadMediaAsync(
        [Description("The message's identifier.")] Guid messageId,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_media_download",
            AutomationMcpAuditor.Resource(messageId),
            async context =>
            {
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                var inlineLimit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
                var file = await mediaReads.ExecuteAsync(context.Actor, messageId, cancellationToken)
                    ?? throw new McpException("The message has no file Pegasus holds.");
                var fileName = WhatsAppFileNames.Usable(file.FileName)
                    ?? string.Create(CultureInfo.InvariantCulture, $"whatsapp-{messageId:N}");
                var sha256 = Convert.ToHexString(SHA256.HashData(file.Content.Span)).ToLowerInvariant();
                AutomationFileDelivery delivery;
                if (AutomationFileContent.CanDeliverInline(file.ContentType, file.Content.Length, inlineLimit))
                {
                    delivery = await AutomationFileContent.DeliverAsync(
                        images,
                        pdfText,
                        fileName,
                        file.ContentType,
                        file.Content.Length,
                        sha256,
                        file.Content,
                        inlineLimit,
                        contentUrl: null,
                        cancellationToken,
                        noContentUrlStep: NoOtherWay);
                }
                else
                {
                    delivery = AutomationFileContent.Withheld(
                        fileName,
                        file.ContentType,
                        file.Content.Length,
                        sha256,
                        AutomationFileContent.InlineLimitNotice(file.Content.Length, file.ContentType, inlineLimit, NoOtherWay),
                        contentUrl: null);
                }

                return AutomationFileContent.ToResult(
                    delivery,
                    new WhatsAppMediaToolResult(
                        messageId,
                        fileName,
                        file.ContentType,
                        file.Content.Length,
                        sha256,
                        delivery.ContentIncluded,
                        delivery.Notice,
                        context.TraceIdentifier));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_link_case",
        Title = "Link WhatsApp messages to a case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Links 1 to 100 WhatsApp messages (an album, a run of related messages) to a Case, as staff do from the WhatsApp page: a message already on the Case is left alone, and the Case's history records it. The Case may be any Case with a workflow (including an ended Case) or a Triage Case. Optionally one follow-on, for a single message: fileAs image or document files the message's file on the Case; recordChase records that the Case was chased by WhatsApp about it (needs chaseRecipient and chaseOutcome); openQuery opens a query on the Case from it. Filing and chasing need the expected case version and use the Case's edit lease; a message's link records each of them once, so asking again changes nothing. eligibleOnly, with the version each message read at (expectedVersions), requires an open Case workflow at a non-terminal stage (never an ended or Triage Case) and links only what is still as the caller read it: undecided, not revoked, with no Case link in any state, in a chat the chat list shows, of a type a Case can be about, not a photograph whose burst or intake is still settling, and not a message the automatic association's evidence, read again at the write, names for another Case; every other message is left and reported per message. Nothing is ever sent by WhatsApp.")]
    public async Task<WhatsAppLinkToolResult> LinkCaseAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The messages' identifiers, 1 to 100.")] IReadOnlyList<Guid> messageIds,
        [Description("Caller idempotency key prefixed 'mcp:', at most 50 characters; replaying it with the same inputs changes nothing.")] string operationKey,
        [Description("Why the messages belong to the Case (at most 1000 characters); omitted, the link says it was made by staff.")] string? reason = null,
        [Description("Follow-on: file the one message's file on the Case as an image (a JPEG, PNG or similar picture) or a document.")] string? fileAs = null,
        [Description("Follow-on: record that the Case was chased by WhatsApp about the one message.")] bool recordChase = false,
        [Description("recordChase: who was chased (at most 500 characters).")] string? chaseRecipient = null,
        [Description("recordChase: what the chase achieved (at most 500 characters).")] string? chaseOutcome = null,
        [Description("recordChase: an optional note (at most 1000 characters).")] string? chaseNote = null,
        [Description("Follow-on: open a query on the Case from the one message.")] bool openQuery = false,
        [Description("openQuery: what the query asks (at most 1000 characters).")] string? queryDetails = null,
        [Description("openQuery: " + CaseQueryMcpTools.CategoryTypeDescription)] string? queryCategoryType = null,
        [Description("openQuery: " + CaseQueryMcpTools.CategoryDescription)] string? queryCategory = null,
        [Description("fileAs and recordChase: " + AutomationToolText.ExpectedCaseVersion)] long? expectedVersion = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        [Description("Act only on what was read: each message is linked only while it still reads as it did (see expectedVersions), and none of fileAs, recordChase and openQuery may be asked. Off, every message goes on the Case or the whole request is refused.")] bool eligibleOnly = false,
        [Description("With eligibleOnly: the version of each message, as its row gave it. One per message.")] IReadOnlyList<WhatsAppExpectedVersionToolInput>? expectedVersions = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_link_case",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                if (!context.IsStaff && options.IsWhatsAppClassifier(context.Actor.SubjectId) && !eligibleOnly)
                {
                    throw new McpException("eligibleOnly needs the version of every message in expectedVersions, as its row gave it.");
                }
                var ids = (messageIds ?? []).Distinct().ToList();
                if (ids.Count is 0 or > LinkWhatsAppMessagesToCase.MaximumMessages || ids.Contains(Guid.Empty))
                {
                    throw new McpException("Give 1 to 100 message identifiers.");
                }

                RequireKeyWithin(key, MaximumLinkKeyLength);
                var target = string.IsNullOrWhiteSpace(fileAs)
                    ? (WhatsAppFileTarget?)null
                    : fileAs.Trim().ToLowerInvariant() switch
                    {
                        "image" => WhatsAppFileTarget.Image,
                        "document" => WhatsAppFileTarget.Document,
                        _ => throw new McpException("The fileAs value must be image or document.")
                    };
                var followOns = (target is null ? 0 : 1) + (recordChase ? 1 : 0) + (openQuery ? 1 : 0);
                if (followOns > 1)
                {
                    throw new McpException("Ask for at most one of fileAs, recordChase and openQuery.");
                }

                if (eligibleOnly && followOns > 0)
                {
                    throw new McpException("eligibleOnly is a plain link: give none of fileAs, recordChase and openQuery with it.");
                }

                if (followOns == 1 && ids.Count != 1)
                {
                    throw new McpException("A follow-on is for exactly one message.");
                }

                if ((target is not null || recordChase) && expectedVersion is null)
                {
                    throw new McpException("Filing a file and recording a chase need expectedVersion.");
                }

                if (recordChase && (string.IsNullOrWhiteSpace(chaseRecipient) || string.IsNullOrWhiteSpace(chaseOutcome)))
                {
                    throw new McpException("The recordChase follow-on needs chaseRecipient and chaseOutcome.");
                }

                (CaseQueryCategoryType Type, CaseQueryCategory? Category)? parsedQueryCategory = openQuery
                    ? CaseQueryMcpTools.ParseCategory(queryCategoryType, queryCategory)
                    : null;

                var versions = ExpectedVersions(expectedVersions, ids, eligibleOnly, "link");
                var hasLeasedFollowOn = target is not null || recordChase;
                var requestHash = AutomationReplayHash.For("pegasus_whatsapp_link_case", context.Actor, new
                    {
                        messageIds, reason, fileAs, recordChase, chaseRecipient, chaseOutcome, chaseNote,
                        openQuery, queryDetails, queryCategoryType, queryCategory, expectedVersion, eligibleOnly, expectedVersions
                    });
                // Eligible-only batches resolve their receipt under the same locks as the link.
                var replay = eligibleOnly ? null : await linkMessages.FindReplayAsync(
                    caseId, key, context.Actor, requestHash, cancellationToken);
                if (followOns == 0 && replay is not null)
                {
                    var standing = await caseActionLinks.ReadLinkStandingAsync(caseId, ids, cancellationToken);
                    var messages = ids.Select(id => new WhatsAppLinkedMessageToolItem(id,
                        standing.TryGetValue(id, out var stands) ? stands ? "already_linked" : "was_unlinked" : "revoked"))
                        .ToList();
                    var linkedCount = messages.Count(item => item.Outcome == "already_linked");
                    return new WhatsAppLinkToolResult(caseId, 0, linkedCount, null, null, null, null, key,
                        Left: messages.Count - linkedCount, Messages: messages, IsReplay: true);
                }
                WhatsAppLinkedMessage? linkedMessage = null;
                if (followOns == 1 && replay is not null)
                {
                    linkedMessage = await caseActionLinks.ReadAsync(caseId, ids[0], cancellationToken);
                    var followOnIsDone = (target is not null ? linkedMessage?.PromotedCaseDocumentId
                        : recordChase ? linkedMessage?.CaseManualChaseId
                        : linkedMessage?.CaseQueryId) is not null;
                    if (replay.Complete || followOnIsDone)
                    {
                        if (!replay.Complete)
                            await linkMessages.CompleteReplayAsync(caseId, key, context.Actor, requestHash,
                                new(false)
                                {
                                    QueryId = openQuery ? linkedMessage?.CaseQueryId : null,
                                    DocumentOccurrenceId = target is not null ? linkedMessage?.PromotedCaseDocumentId : null
                                }, cancellationToken);
                        var stands = linkedMessage is not null;
                        var actionName = target is { } existingTarget
                            ? existingTarget == WhatsAppFileTarget.Image ? "file_image" : "file_document"
                            : recordChase ? "chase" : "query";
                        return new WhatsAppLinkToolResult(caseId, 0, stands ? 1 : 0, actionName,
                            linkedMessage?.PromotedCaseDocumentId ?? replay.Completion?.DocumentOccurrenceId, true,
                            openQuery ? linkedMessage?.CaseQueryId ?? replay.Completion?.QueryId : null, key,
                            Left: stands ? 0 : 1,
                            Messages: [new(ids[0], stands ? "already_linked" : "was_unlinked")],
                            ImageAlreadyHeld: replay.Completion?.ImageAlreadyHeld == true,
                            IsReplay: true);
                    }
                    if (linkedMessage is null)
                        throw new McpException("The message is not linked to this case.");
                }

                Task<WhatsAppLinkMessagesResult> LinkAsync((long ExpectedVersion, string Token)? followOnLease = null) =>
                    Translate(() => linkMessages.ExecuteAsync(
                        new(context.Actor, caseId, ids, reason, key, eligibleOnly, versions)
                        {
                            CallerRequestHash = requestHash,
                            FollowOnLease = followOnLease
                        }, cancellationToken));

                // Filing and chasing hold the Case before the link is made: a Case that moved past
                // expectedVersion refuses the call with nothing linked, and system work that
                // follows the link cannot refuse the follow-on of the same call.
                WhatsAppLinkMessagesResult? heldLink = null;
                async Task<T> LinkAndFollowOnAsync<T>(long version, Func<string, Task<T>> followOnAct)
                {
                    try
                    {
                        var heldToken = editLeaseToken;
                        if (replay is not null && !string.IsNullOrWhiteSpace(heldToken)
                            && !await workflowQueries.IsLiveLeaseAsync(caseId, context.Actor, heldToken, cancellationToken))
                            heldToken = null;
                        return await leases.RunCaseAsync(
                            caseId,
                            version,
                            heldToken,
                            context.Actor,
                            replay is null ? key : Guid.NewGuid().ToString("N"),
                            async token =>
                            {
                                heldLink = replay is null ? await LinkAsync((version, token)) :
                                    new WhatsAppLinkMessagesResult(0, 1, [new(ids[0], WhatsAppLinkMessageOutcome.AlreadyLinked)]);
                                return await Translate(() => followOnAct(token));
                            },
                            cancellationToken);
                    }
                    catch (KeyNotFoundException) when (heldLink is null)
                    {
                        throw new McpException("The case was not found.");
                    }
                }

                // A repeat that gets here found its link standing, so it makes none.
                var linked = hasLeasedFollowOn ? null
                    : replay is null ? await LinkAsync()
                    : new WhatsAppLinkMessagesResult(0, 1, [new(ids[0], WhatsAppLinkMessageOutcome.AlreadyLinked)]);
                string? followOn = null;
                Guid? occurrence = null;
                bool? alreadyDone = null;
                var completedPendingLink = false;
                Guid? queryId = null;
                var messageId = ids[0];
                var followOnVersion = replay is null || !hasLeasedFollowOn ? expectedVersion :
                    (await workflowQueries.GetAsync(caseId, cancellationToken)
                        ?? throw new McpException("The case was not found.")).Version;
                if (target is { } fileTarget)
                {
                    var version = followOnVersion!.Value;
                    var filed = await LinkAndFollowOnAsync(
                        version,
                        token => fileMedia.ExecuteAsync(
                            new(context.Actor, caseId, messageId, fileTarget, key, version, token), cancellationToken));
                    followOn = fileTarget == WhatsAppFileTarget.Image ? "file_image" : "file_document";
                    occurrence = filed.DocumentOccurrenceId;
                    completedPendingLink = replay is not null && filed.LinkedNow;
                    alreadyDone = filed.AlreadyFiled && !completedPendingLink;
                }
                else if (recordChase)
                {
                    var version = followOnVersion!.Value;
                    followOn = "chase";
                    try
                    {
                        await LinkAndFollowOnAsync(
                            version,
                            token => recordCaseChase.ExecuteAsync(
                                new(
                                    messageId,
                                    new ManualChaseRecord(
                                        caseId,
                                        version,
                                        token,
                                        context.Actor,
                                        key + "-chase",
                                        RecordWhatsAppCaseChase.Channel,
                                        chaseRecipient!,
                                        timeProvider.GetUtcNow(),
                                        chaseOutcome!,
                                        chaseNote)),
                                cancellationToken));
                        alreadyDone = false;
                    }
                    catch (McpException exception) when (exception.Message == AlreadyRecordedSentence)
                    {
                        alreadyDone = true;
                    }
                }
                else if (openQuery)
                {
                    followOn = "query";
                    var (parsedType, parsedCategory) = parsedQueryCategory!.Value;
                    try
                    {
                        queryId = await Translate(() => openCaseQuery.ExecuteAsync(
                            new(context.Actor, caseId, messageId, key + "-query", queryDetails, parsedType, parsedCategory),
                            cancellationToken));
                        alreadyDone = false;
                    }
                    catch (McpException exception) when (exception.Message == AlreadyRecordedSentence)
                    {
                        alreadyDone = true;
                    }
                }

                if (followOns == 1)
                    await linkMessages.CompleteReplayAsync(caseId, key, context.Actor, requestHash,
                        new(followOn == "file_image" && occurrence is null && alreadyDone == true)
                        {
                            QueryId = queryId,
                            DocumentOccurrenceId = occurrence
                        },
                        cancellationToken);
                var made = (linked ?? heldLink)!;
                return new WhatsAppLinkToolResult(
                    caseId, made.Linked, made.AlreadyLinked, followOn, occurrence, alreadyDone, queryId, key,
                    Left: made.Messages.Count(item => item.Outcome is not (WhatsAppLinkMessageOutcome.Linked or WhatsAppLinkMessageOutcome.AlreadyLinked)),
                    Messages: [.. made.Messages.Select(item => new WhatsAppLinkedMessageToolItem(item.MessageId, LinkOutcomeText(item.Outcome)))],
                    ImageAlreadyHeld: followOn == "file_image" && occurrence is null && alreadyDone == true,
                    IsReplay: made.IsReplay || (replay is not null && !completedPendingLink && made.Linked == 0
                        && alreadyDone == true));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_unlink_case",
        Title = "Unlink a WhatsApp message from a case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Ends one WhatsApp message's link to a Case, as staff do from the WhatsApp page. The link stays on record with who ended it and why, and the automatic sweep never links that message to a Case again. What was already made from the link (a filed file, a chase, a query) stays.")]
    public async Task<WhatsAppUnlinkToolResult> UnlinkCaseAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The message's identifier.")] Guid messageId,
        [Description("Caller idempotency key prefixed 'mcp:', at most 60 characters; replaying it changes nothing.")] string operationKey,
        [Description("Why the link ends (at most 1000 characters).")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_unlink_case",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                RequireKeyWithin(key, LinkWhatsAppMessagesToCase.MaximumOperationKeyLength);
                var result = await Translate(() => unlinkMessage.ExecuteAsync(
                    new(context.Actor, caseId, messageId, reason, key), cancellationToken));
                return new WhatsAppUnlinkToolResult(caseId, messageId, result.Replayed, key);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_mark_no_case",
        Title = "Mark WhatsApp chatter as needing no case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Marks 1 to 100 undecided WhatsApp messages as needing no Case: NoCaseNeeded for chatter that belongs to no Case (\"Morning\", \"Cheers\"), or PrePegasusCase for a job dealt with before Pegasus held Cases. Only a message that is undecided and linked to no Case changes; a message that already carries any decision, or stands linked to a Case, is reported as it is and never overwritten. With eligibleOnly and the version each message read at (expectedVersions), a message is also left when a link of it was ended, it is revoked, it is not at the version read, its chat is one the chat list hides, it is of a type that carries nothing a Case can be about, its photograph's burst or intake record is still settling, or the automatic association is about to link it to a Case. Each message's outcome is returned.")]
    public async Task<WhatsAppMarkToolResult> MarkNoCaseAsync(
        [Description("The messages' identifiers, 1 to 100.")] IReadOnlyList<Guid> messageIds,
        [Description("NoCaseNeeded or PrePegasusCase.")] string decision,
        [Description("Caller idempotency key prefixed 'mcp:'; replaying it with the same inputs changes nothing.")] string operationKey,
        [Description("Why (at most 1000 characters).")] string? reason = null,
        [Description("Act only on what was read: a message is marked only while it still reads as it did (see expectedVersions).")] bool eligibleOnly = false,
        [Description("With eligibleOnly: the version of each message, as its row gave it. One per message.")] IReadOnlyList<WhatsAppExpectedVersionToolInput>? expectedVersions = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_mark_no_case",
            AllMessages,
            operationKey,
            async (context, key) =>
            {
                if (!context.IsStaff && options.IsWhatsAppClassifier(context.Actor.SubjectId) && !eligibleOnly)
                {
                    throw new McpException("eligibleOnly needs the version of every message in expectedVersions, as its row gave it.");
                }
                var parsed = AutomationMcpErrors.ParseName<WhatsAppTriageDecision>(
                    decision, "The decision must be NoCaseNeeded or PrePegasusCase.");
                var ids = (messageIds ?? []).Distinct().ToList();
                if (ids.Count is 0 or > MarkWhatsAppMessagesNoCase.MaximumMessages || ids.Contains(Guid.Empty))
                {
                    throw new McpException("Give 1 to 100 message identifiers.");
                }

                var versions = ExpectedVersions(expectedVersions, ids, eligibleOnly, "mark");
                var marked = await markNoCase.ExecuteAsync(
                    new(context.Actor, ids, parsed, reason, key, eligibleOnly, versions), cancellationToken);
                return new WhatsAppMarkToolResult(
                    [.. marked.Select(item => new WhatsAppMarkedToolItem(item.MessageId, OutcomeText(item.Outcome)))],
                    marked.Count(item => item.Outcome == WhatsAppMarkOutcome.Marked),
                    key);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_chat_set_category",
        Title = "Set a WhatsApp chat's category",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Sets one WhatsApp chat's category: Business, CE internal or Private. A Private or CE internal chat is left out of the chat lists and of the messages waiting for a decision unless that category is asked for; its messages already linked to a Case stay linked. Read the chat first with pegasus_whatsapp_chat_get and give the version it answered. A chat that already has the category is left as it is.")]
    public async Task<WhatsAppChatCategoryToolResult> SetChatCategoryAsync(
        [Description("The chat's identifier, from pegasus_whatsapp_chat_list.")] Guid chatId,
        [Description("Business, CE internal or Private.")] string category,
        [Description("The chat's version, as pegasus_whatsapp_chat_get gave it.")] long expectedVersion,
        [Description("Caller idempotency key prefixed 'mcp:'; replaying it with the same inputs changes nothing and answers isReplay true.")] string operationKey,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_chat_set_category",
            AutomationMcpAuditor.Resource(chatId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(chatId, "chat identifier");
                RequireKeyWithin(key, SetWhatsAppChatFileIntake.MaximumOperationKeyLength);
                var parsed = WhatsAppAuditCategories.Settable(category)
                    ?? throw new McpException("The category must be one of: Business, CE internal, Private.");
                if (expectedVersion < 0)
                {
                    throw new McpException("Give the chat's version, as pegasus_whatsapp_chat_get gave it.");
                }

                try
                {
                    var set = await setChatCategory.ExecuteAsync(
                        new(context.Actor, chatId, parsed, expectedVersion, key), cancellationToken);
                    return new WhatsAppChatCategoryToolResult(chatId, set.Category, set.Version, set.Replayed, key);
                }
                catch (WhatsAppLinkException exception)
                {
                    throw new McpException(exception.Error switch
                    {
                        WhatsAppLinkError.ChatNotFound => "The chat was not found.",
                        WhatsAppLinkError.StaleVersion =>
                            "The chat changed since it was read; read it again with pegasus_whatsapp_chat_get and retry.",
                        WhatsAppLinkError.OperationConflict => "The operation key was already used with different details.",
                        _ => "The category was not set."
                    });
                }
            },
            cancellationToken);
    }

    private static readonly string[] AuditCategories =
    [
        WhatsAppAuditCategories.Business,
        WhatsAppAuditCategories.CeInternal,
        WhatsAppAuditCategories.Private,
        WhatsAppAuditCategories.All
    ];

    /// <summary>
    /// What a WhatsApp download's notice offers where another download's
    /// offers fetching contentUrl: Pegasus offers no URL for a WhatsApp file.
    /// </summary>
    private const string NoOtherWay = "Pegasus has no other way to hand a WhatsApp file over.";

    private const string AlreadyRecordedSentence =
        "The message's link already records one: nothing was added.";

    private static string OutcomeText(WhatsAppMarkOutcome outcome) => outcome switch
    {
        WhatsAppMarkOutcome.Marked => "marked",
        WhatsAppMarkOutcome.AlreadyMarked => "already_marked",
        WhatsAppMarkOutcome.AlreadyDecided => "already_decided",
        WhatsAppMarkOutcome.StandsLinked => "stands_linked",
        WhatsAppMarkOutcome.WasUnlinked => "was_unlinked",
        WhatsAppMarkOutcome.Revoked => "revoked",
        WhatsAppMarkOutcome.Changed => "changed",
        WhatsAppMarkOutcome.HiddenChat => "hidden_chat",
        WhatsAppMarkOutcome.RulePointsElsewhere => "rule_points_elsewhere",
        WhatsAppMarkOutcome.BurstPending => "burst_pending",
        WhatsAppMarkOutcome.IneligibleType => "ineligible_type",
        _ => "not_found"
    };

    private static string LinkOutcomeText(WhatsAppLinkMessageOutcome outcome) => outcome switch
    {
        WhatsAppLinkMessageOutcome.Linked => "linked",
        WhatsAppLinkMessageOutcome.AlreadyLinked => "already_linked",
        WhatsAppLinkMessageOutcome.StandsLinked => "stands_linked",
        WhatsAppLinkMessageOutcome.WasUnlinked => "was_unlinked",
        WhatsAppLinkMessageOutcome.Decided => "decided",
        WhatsAppLinkMessageOutcome.Revoked => "revoked",
        WhatsAppLinkMessageOutcome.Changed => "changed",
        WhatsAppLinkMessageOutcome.HiddenChat => "hidden_chat",
        WhatsAppLinkMessageOutcome.RulePointsElsewhere => "rule_points_elsewhere",
        WhatsAppLinkMessageOutcome.BurstPending => "burst_pending",
        WhatsAppLinkMessageOutcome.IneligibleType => "ineligible_type",
        _ => "not_found"
    };

    /// <summary>
    /// The versions a write acting only on what it read expects: none when it
    /// does not act that way (one given then is refused), and one per message
    /// when it does.
    /// </summary>
    private static Dictionary<Guid, long>? ExpectedVersions(
        IReadOnlyList<WhatsAppExpectedVersionToolInput>? expectedVersions,
        IReadOnlyList<Guid> ids,
        bool eligibleOnly,
        string what)
    {
        var given = expectedVersions ?? [];
        if (!eligibleOnly)
        {
            return given.Count == 0 ? null : throw new McpException($"expectedVersions belong with eligibleOnly: the {what} was not asked to act only on what was read.");
        }

        var versions = new Dictionary<Guid, long>();
        foreach (var item in given)
        {
            if (item is null || !ids.Contains(item.MessageId) || item.Version < 0)
            {
                throw new McpException("expectedVersions names the messages of the request, each at the version its row gave (zero or more).");
            }

            versions[item.MessageId] = item.Version;
        }

        return ids.All(id => versions.ContainsKey(id))
            ? versions
            : throw new McpException($"eligibleOnly needs the version of every message in expectedVersions, as its row gave it.");
    }

    private static WhatsAppPage PageOf(DateTimeOffset? beforeUtc, Guid? beforeId, int take) =>
        new WhatsAppPage(beforeUtc, beforeId, take).Normalized();

    /// <summary>The next page starts after the last message of a full page.</summary>
    private static WhatsAppCursorToolItem? NextOf(IReadOnlyList<WhatsAppMessageRow> rows, WhatsAppPage page) =>
        rows.Count > 0 && rows.Count >= page.Take
            ? new(rows[^1].TimestampUtc, rows[^1].MessageId)
            : null;

    private static string? ParseCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return null;
        }

        return AuditCategories
            .FirstOrDefault(known => string.Equals(known, category.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException("The category must be one of: Business, CE internal, Private, All.");
    }

    private static void RequireKeyWithin(string key, int maximum)
    {
        if (key.Length > maximum)
        {
            throw new McpException($"The operation key of a WhatsApp write is at most {maximum} characters.");
        }
    }

    /// <summary>A refusal of a link or an action, in the words an agent reads.</summary>
    private static async Task<T> Translate<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (WhatsAppCaseLinkException exception)
        {
            throw new McpException(exception.Error switch
            {
                WhatsAppCaseLinkError.CaseNotFound => "The case was not found.",
                WhatsAppCaseLinkError.CaseNotLinkable => "The case cannot take a WhatsApp link: it has no open workflow and is not a Triage Case.",
                WhatsAppCaseLinkError.MessageNotFound => "A message was not found.",
                WhatsAppCaseLinkError.LinkNotFound => "The message is not linked to this case.",
                WhatsAppCaseLinkError.NoFileToFile => "The message has no file Pegasus holds, or it was revoked.",
                WhatsAppCaseLinkError.NotAnImage => "The message's file is not an image; file it as a document.",
                WhatsAppCaseLinkError.AlreadyRecorded => AlreadyRecordedSentence,
                _ => "The message's link to the case could not be changed."
            });
        }
    }
}
