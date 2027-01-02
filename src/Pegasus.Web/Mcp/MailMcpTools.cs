using System.ComponentModel;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record MailToolMailbox(
    string MailboxId,
    string MailboxAddress,
    bool IsPolled);

internal sealed record MailToolFreshness(
    string State,
    DateTimeOffset? LastSuccessfulUpdateAtUtc);

internal sealed record MailToolSummary(
    Guid Id,
    string MailboxId,
    string MailboxAddress,
    string? SenderAddress,
    string? SenderDisplayName,
    string? EffectiveSenderAddress,
    string? Subject,
    string? BodyExcerpt,
    DateTimeOffset ReceivedAtUtc,
    bool IsRead,
    int AttachmentCount,
    string? ProcessingOutcome,
    Guid? IntakeReceiptId,
    Guid? CaseId,
    string? CaseReference,
    bool IsTriageCase,
    MailToolClassificationResult? Classification,
    string? ClassificationActor)
{
    public Guid? ImageIntakeId { get; init; }
    public string? ImageIntakeReference { get; init; }
    public string? ImageIntakeState { get; init; }

    /// <summary>response_needed, replied, or null for no tag.</summary>
    public string? ResponseTag { get; init; }

    /// <summary>When Pegasus kept the message, which can be later than when it was received.</summary>
    public DateTimeOffset RetainedAtUtc { get; init; }
}

internal sealed record MailToolPage(
    IReadOnlyList<MailToolSummary> Items,
    string? Continuation,
    bool HasUnretainedHistory,
    IReadOnlyList<MailToolMailbox> Mailboxes,
    MailToolFreshness Freshness,
    int? AwaitingDecisionCount);

internal sealed record MailToolPredicate(
    string Key,
    bool Matched,
    string Detail);

internal sealed record MailToolClassificationResult(
    string Outcome,
    string? Category,
    IReadOnlyList<MailToolPredicate> Predicates,
    string Reason,
    string PolicyKey,
    int PolicyVersion,
    string? CaseType,
    bool IsReplyContext);

internal sealed record MailToolCorrectionHistoryEntry(
    int Version,
    MailToolClassificationResult Before,
    MailToolClassificationResult After,
    string Actor,
    string Reason,
    DateTimeOffset CorrectedAtUtc);

internal sealed record MailToolClassification(
    int Version,
    MailToolClassificationResult Current,
    string CurrentActor,
    DateTimeOffset CurrentDecidedAtUtc,
    IReadOnlyList<MailToolCorrectionHistoryEntry> History,
    IReadOnlyList<MailClassificationSelection.SelectionOption> CorrectionOptions)
{
    /// <summary>Whether a correction's key had already recorded it; null on a read.</summary>
    public bool? IsReplay { get; init; }
}

internal sealed record MailToolAttachment(
    string FileName,
    string MediaType,
    long ContentLength);

internal sealed record MailToolThreadEntry(
    Guid Id,
    string? SenderDisplayName,
    string? SenderAddress,
    string? Subject,
    DateTimeOffset ReceivedAtUtc,
    string Folder);

internal sealed record MailToolDetail(
    MailToolSummary Summary,
    string Folder,
    IReadOnlyList<string> ToAddresses,
    IReadOnlyList<string> CcAddresses,
    string? BodyPlainText,
    string? FreshBodyPlainText,
    IReadOnlyList<MailToolAttachment> Attachments,
    IReadOnlyList<MailToolThreadEntry> Thread,
    string? ClassificationOutcome,
    string? RouteDisposition,
    MailToolClassification? Classification,
    long? IntakeVersion,
    bool CanLinkCase,
    bool CanChangeLinkedCase,
    long? LinkedCaseVersion,
    string CorrelationId,
    IReadOnlyList<string> FilesAlreadyHeld)
{
    /// <summary>Whether a link act's key had already recorded it; null on a read.</summary>
    public bool? IsReplay { get; init; }
}

/// <summary>One attachment's extracted text, as pegasus_mail_attachment_text returns it.</summary>
internal sealed record MailToolAttachmentText(
    Guid MessageId,
    int AttachmentOrdinal,
    string FileName,
    string MediaType,
    string? Text,
    bool IsTruncated,
    string CorrelationId);

internal sealed record MailToolPhotoRegistrations(
    Guid MessageId,
    string State,
    string? Registration,
    IReadOnlyList<string> ReadRegistrations,
    string CorrelationId);

internal sealed record MailToolLinkDestination(
    Guid CaseId,
    string Reference,
    string? Registration,
    string? Claimant,
    string? Principal,
    string? State,
    string? TriageState,
    bool IsTriageCase,
    long Version);

internal sealed record MailToolLinkDestinations(
    Guid MessageId,
    long IntakeVersion,
    IReadOnlyList<MailToolLinkDestination> Items,
    string CorrelationId);

internal sealed record MailToolMailboxSearchItem(
    string MailboxId,
    string MailboxAddress,
    string MessageId,
    Guid? RetainedMessageId,
    string? Subject,
    string? SenderAddress,
    DateTimeOffset? ReceivedAtUtc,
    string? Preview);

internal sealed record MailToolMailboxSearchMailbox(
    string MailboxId,
    string MailboxAddress,
    string State);

/// <summary>The read-only approved-mailbox search: headers only.</summary>
internal sealed record MailToolMailboxSearch(
    string Query,
    IReadOnlyList<MailToolMailboxSearchItem> Items,
    IReadOnlyList<MailToolMailboxSearchMailbox> Mailboxes,
    bool IsTruncated,
    string State,
    string TraceIdentifier);

internal sealed record MailToolOldSystemFolder(
    string FolderId,
    string Name,
    DateTimeOffset? ModifiedAtUtc);

/// <summary>The read-only old-system folder search: names only.</summary>
internal sealed record MailToolOldSystemFolderSearch(
    string Query,
    IReadOnlyList<MailToolOldSystemFolder> Items,
    bool IsTruncated,
    string State,
    string TraceIdentifier);

/// <summary>
/// A dismiss or restore answers IsDismissed; a response tag act answers
/// IsResponseNeededMarked and IsResponseNeededRemoved.
/// </summary>
internal sealed record MailActionToolResult(
    Guid MessageId,
    string Action,
    bool? IsDismissed,
    bool IsReplay,
    string OperationKey)
{
    public bool? IsResponseNeededMarked { get; init; }
    public bool? IsResponseNeededRemoved { get; init; }
}

internal sealed record MailOpenQueryToolResult(
    Guid QueryId,
    Guid CaseId,
    Guid MessageId,
    string OperationKey,
    string CategoryType,
    string? Category);

internal enum MailLinkAction
{
    Link,
    Unlink,
    Change
}

/// <summary>
/// The classified-email workspace for the Automation Actor: the same Core
/// queries and the same commands the staff mail pages call, behind the
/// per-area <c>automation.mail</c> scope. Reads mirror the workspace list and
/// message detail; the mutations are the staff-equivalent classification
/// correction, Link to case, Unlink and Change linked Case, and Dismiss and
/// Restore (Pegasus-side only). Nothing here sends mail:
/// sending is <c>pegasus_mail_send</c>, under <c>automation.send</c>.
/// </summary>
[McpServerToolType]
internal sealed class MailMcpTools(
    IUploadImageReview imageFilings,
    ListRetainedMail listRetainedMail,
    ListRetainedMailByCursor listRetainedMailByCursor,
    GetRetainedMail getRetainedMail,
    GetRetainedMailFreshness getFreshness,
    CorrectRetainedMailClassification correctClassification,
    DismissRetainedMail dismiss,
    RestoreRetainedMail restore,
    MarkResponseNeeded markResponseNeeded,
    RemoveResponseNeeded removeResponseNeeded,
    IGetIntake getIntake,
    IIntakeAssociationDestinationQueries destinations,
    ILinkIntake linkIntake,
    IReverseIntakeLink reverseLink,
    IOpenCaseQuery openCaseQuery,
    OneCommandEdit leases,
    AutomationMcpAuditor auditor,
    SearchApprovedMailboxes searchMailboxes,
    IRetainedMailQueries retainedMailQueries,
    SearchOldSystemCaseFolders searchOldSystemFolders,
    GetRetainedMailAttachmentText attachmentText,
    GetRetainedMailPhotoRegistrations photoRegistrations)
{
    private const string MessageIdDescription = "The retained Pegasus message GUID from pegasus_mail_list, or retainedMessageId in a mailbox-search result. It is distinct from that result's string messageId.";

    [McpServerTool(
        Name = "pegasus_mail_mailbox_search",
        Title = "Search the approved mailboxes",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Read-only. Searches one approved mailbox, or every approved mailbox, in Outlook for a term (a case reference, registration, claimant or claim number), in every folder that holds mail (Inbox, Deleted Items, Sent Items and the rest; not the In-Place Archive), and returns message headers only: subject, sender, received time and a short preview. messageId is Graph's immutable string id scoped to mailboxId; it is not a Pegasus message GUID. retainedMessageId is the Pegasus GUID only when that exact mailbox and immutable id match an already retained message; otherwise it is null. Use retainedMessageId with pegasus_mail_get for the retained body and attachment metadata. An unretained hit has no body or attachment reader here; this search does not retain it. Nothing in any mailbox is marked read, moved or changed. A mailbox the tenant has not admitted reports unavailable; state is unavailable when no mailbox answered.")]
    public async Task<MailToolMailboxSearch> MailboxSearchAsync(
        [Description("The search text, 1 to 200 characters.")] string query,
        [Description("Optional approved mailbox identifier from pegasus_mail_list; omit it to search every approved mailbox.")] Guid? mailbox = null,
        [Description("Messages per mailbox, 1 to 100.")] int pageSize = OldSystemLookupBounds.MaximumItems,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_mailbox_search",
            mailbox?.ToString("D") ?? "approved-mailboxes",
            async context =>
            {
                var result = await searchMailboxes.ExecuteAsync(
                    context.Actor, mailbox, query, pageSize, cancellationToken);
                var retainedIds = new Dictionary<(Guid MailboxId, string MessageId), Guid>();
                foreach (var mailboxPage in result.Items.GroupBy(item => item.MailboxId))
                {
                    var pageMatches = await retainedMailQueries.FindMailboxSearchMatchesAsync(
                        mailboxPage.Key,
                        mailboxPage.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).ToArray(),
                        cancellationToken);
                    foreach (var match in pageMatches)
                    {
                        retainedIds[(mailboxPage.Key, match.Key)] = match.Value;
                    }
                }
                return new MailToolMailboxSearch(
                    query.Trim(),
                    result.Items.Select(item => new MailToolMailboxSearchItem(
                        item.MailboxId.ToString("D"),
                        item.MailboxAddress,
                        item.MessageId,
                        retainedIds.TryGetValue((item.MailboxId, item.MessageId), out var retainedId) ? retainedId : null,
                        item.Subject,
                        item.SenderAddress,
                        item.ReceivedAtUtc,
                        item.Preview)).ToArray(),
                    result.Mailboxes.Select(item => new MailToolMailboxSearchMailbox(
                        item.MailboxId.ToString("D"),
                        item.MailboxAddress,
                        LookupState(item.State))).ToArray(),
                    result.IsTruncated,
                    LookupState(result.State),
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_old_system_folder_search",
        Title = "Search the old system's case folders",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Read-only. Searches below the old system's Box folder for the term as an exact phrase, in the job folders' names and in the names and text of everything filed in them, and returns the job folders that matched, by name and identity only. The job folders are named by the firm's own Case reference; a saved instruction, letter or report filed in one finds it by the Principal's reference, claim number, the registration or the claimant's name. A reference-shaped term keeps a folder matched by its own name only when that name is the reference as a whole token. No content is returned and nothing is written. state is unavailable when that folder is not configured or Box could not be read. Use it to see whether a case an e-mail refers to is one run in the old system.")]
    public async Task<MailToolOldSystemFolderSearch> OldSystemFolderSearchAsync(
        [Description("The search text, 1 to 200 characters.")] string query,
        [Description("Folders to return, 1 to 100.")] int pageSize = OldSystemLookupBounds.MaximumItems,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_old_system_folder_search",
            "old-system-folders",
            async context =>
            {
                var result = await searchOldSystemFolders.ExecuteAsync(
                    context.Actor, query, pageSize, cancellationToken);
                return new MailToolOldSystemFolderSearch(
                    query.Trim(),
                    result.Items.Select(item => new MailToolOldSystemFolder(
                        item.FolderId, item.Name, item.ModifiedAtUtc)).ToArray(),
                    result.IsTruncated,
                    LookupState(result.State),
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    private static string LookupState(OldSystemLookupState state) =>
        state == OldSystemLookupState.Available ? "available" : "unavailable";

    [McpServerTool(
        Name = "pegasus_mail_list",
        Title = "List retained mail",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the retained mail workspace, newest first: one page of messages with the mailboxes that hold retained mail and how fresh the workspace is. Each message names its Case by caseId and caseReference; isTriageCase is true when that Case is a Triage Case, whose reference starts t. and which is not an instruction Case; classificationActor is who decided its current type (system-worker: for the pipeline); retainedAtUtc is when Pegasus kept the message, which can be later than when it was received. Defaults to every mailbox and the inbox scope. retainedAfterUtc and retainedUntilUtc narrow any folder to the messages Pegasus kept in that window; the order stays by when a message was received. The first page, called without a continuation, also carries awaitingDecisionCount: the Inbox messages the pipeline decided that are Unclassified or have no Case, counted outside this list's filters. Reads the retained record only; nothing is marked read in any mailbox.")]
    public async Task<MailToolPage> ListAsync(
        [Description("Optional exact mailbox identity from the mailboxes list. Omit for every mailbox.")] string? mailbox = null,
        [Description("Optional folder scope: inbox, sent, or dismissed. Defaults to inbox. dismissed lists messages dismissed in the last 30 days; an older one is still read by its id.")] string? folder = null,
        [Description("Only messages Pegasus kept after this time (exclusive), in any folder. When Pegasus kept a message can be later than when it was received.")] DateTimeOffset? retainedAfterUtc = null,
        [Description("Only messages Pegasus kept at or before this time (inclusive), in any folder.")] DateTimeOffset? retainedUntilUtc = null,
        [Description("Opaque continuation returned by the preceding call.")] string? continuation = null,
        [Description("Page size from 1 to 100; 0 selects 50.")] int pageSize = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_list",
            "mail",
            async context =>
            {
                var requested = string.IsNullOrWhiteSpace(folder) ? "inbox" : folder.Trim();
                var dismissed = string.Equals(requested, "dismissed", StringComparison.Ordinal);
                var folderScope = requested switch
                {
                    "inbox" or "dismissed" => MailFolderScope.Inbox,
                    "sent" => MailFolderScope.Sent,
                    _ => throw new McpException("The folder scope must be inbox, sent, or dismissed.")
                };
                if (retainedAfterUtc >= retainedUntilUtc)
                {
                    throw new McpException("retainedAfterUtc must be earlier than retainedUntilUtc.");
                }

                var scope = new MailWorkspaceScope(
                    Guid.TryParse(mailbox, out var mailboxId) && mailboxId != Guid.Empty
                        ? mailboxId
                        : null,
                    folderScope,
                    DismissedOnly: dismissed)
                {
                    RetainedAfterUtc = retainedAfterUtc,
                    RetainedUntilUtc = retainedUntilUtc
                };
                var page = await listRetainedMailByCursor.ExecuteAsync(
                    context.Actor, scope, continuation, pageSize == 0 ? null : pageSize, cancellationToken);
                var next = page.NextCursor;
                var mailboxes = await listRetainedMail.ListMailboxesAsync(
                    context.Actor,
                    cancellationToken);
                var freshness = await getFreshness.ExecuteAsync(context.Actor, cancellationToken);
                // On the first page only: a caller compares it with what its
                // scan found, once per scan (#1892).
                int? awaitingDecisionCount = string.IsNullOrWhiteSpace(continuation)
                    ? await listRetainedMail.CountAwaitingAutomationDecisionAsync(context.Actor, cancellationToken)
                    : null;
                return new MailToolPage(
                    page.Items.Select(Map).ToArray(),
                    next,
                    page.HasUnretainedHistory,
                    mailboxes.Select(item => new MailToolMailbox(
                        item.MailboxId.ToString("D"),
                        item.MailboxAddress,
                        item.IsPolled)).ToArray(),
                    new(
                        MailListCodes.FreshnessStatus(freshness.State),
                        freshness.LastSuccessfulUpdateAtUtc),
                    awaitingDecisionCount);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_get",
        Title = "Get retained mail detail",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Gets one retained message: recipients, body text and its fresh text (what the sender wrote, without the history quoted beneath it), attachment names, thread (the mailbox's kept messages of the conversation, sent and received, each with its folder), the versioned classification decision (its category code, or none while Unclassified) with its permanent correction history, the correction options, and the intake version with whether the message can be linked to a Case, or, once linked, whether its linked Case can be changed and the linked Case's version (the Case workflow version, or the Triage version for a Triage Case) that pegasus_mail_link_case unlink and change check. Attachments are listed by name, type and size; their content is not returned here — a message attached to a Case exposes its documents through the document tools.")]
    public async Task<MailToolDetail> GetAsync(
        [Description(MessageIdDescription)] Guid messageId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_get",
            messageId.ToString("D"),
            context => ReadDetailAsync(context, messageId, cancellationToken),
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_open_query",
        Title = "Open a query on a message",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Opens a query on a retained message linked to a Report sent Case, as the Case's Open query does. The message must hold no non-withdrawn query. Requires categoryType (TpiQuery, ClientQuery or Miscellaneous) and category unless Miscellaneous. A new query is Unassigned. Needs a mcp:-prefixed operation key.")]
    public async Task<MailOpenQueryToolResult> OpenQueryAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(CaseQueryMcpTools.CategoryTypeDescription)] string categoryType,
        [Description(CaseQueryMcpTools.CategoryDescription)] string? category = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_open_query",
            messageId.ToString("D"),
            operationKey,
            async (context, key) =>
            {
                var id = AutomationMcpErrors.RequireId(messageId, "retained message identifier");
                var (parsedType, parsedCategory) = CaseQueryMcpTools.ParseCategory(categoryType, category);
                var detail = await getRetainedMail.ExecuteAsync(context.Actor, id, cancellationToken)
                    ?? throw new McpException("The retained message was not found.");
                if (detail.Summary.CaseId is not { } caseId || detail.Summary.IsTriageCase)
                {
                    throw new McpException("The message is not linked to a Case.");
                }

                var queryId = await openCaseQuery.ExecuteAsync(
                    new(caseId, context.Actor, key, id, null, null, parsedType, parsedCategory),
                    cancellationToken);
                return new MailOpenQueryToolResult(
                    queryId, caseId, id, key, parsedType.ToString(), parsedCategory?.ToString());
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_correct_classification",
        Title = "Correct mail classification",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Corrects one retained message's type as the staff workspace does. Accepts correspondence, new-instruction, triage-request, cancellation, pre-pegasus-case, or the combined new-instruction:Inspection form (and Audit, InspectionAndAudit). A split new-instruction also needs workType. Requires a reason, the expected classification version, and a mcp:-prefixed operation key. The same key repeating a recorded correction returns the classification as it stands, with isReplay true; the key with other details is refused.")]
    public async Task<MailToolClassification> CorrectClassificationAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description("The classification version last read, for optimistic concurrency.")] int expectedClassificationVersion,
        [Description("correspondence, a category code, or new-instruction:Inspection.")] string classificationKey,
        [Description("Why this classification is being corrected (1 to 500 characters).")] string reason,
        [Description("Caller idempotency key, prefixed mcp:.")] string operationKey,
        [Description("The case type a New instruction names: Inspection (Collision Engineers' own report; desktop or from images does not make it an Audit), Audit (auditing another engineering firm's original report, attached or not, or auditing a garage's repair for a Principal on the garage authorisation & invoice workflow) or InspectionAndAudit (both); required only with the new-instruction key.")] string? workType = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_correct_classification",
            messageId.ToString("D"),
            operationKey,
            async (context, key) =>
            {
                if (!MailClassificationSelection.TryParseSelection(
                        classificationKey, workType, out var category, out var caseType))
                {
                    throw new McpException(MailClassificationSelection.UnknownSelectionMessage);
                }

                var request = new CorrectMailClassificationRequest(
                    AutomationMcpErrors.RequireId(messageId, "retained message identifier"),
                    expectedClassificationVersion,
                    category,
                    reason,
                    caseType)
                { OperationKey = key };
                var replayed = await correctClassification.FindReplayAsync(context.Actor, request, cancellationToken);
                var dossier = replayed;
                if (dossier is null)
                {
                    try
                    {
                        dossier = await correctClassification.ExecuteAsync(context.Actor, request, cancellationToken);
                    }
                    catch (MailClassificationConcurrencyException)
                    {
                        // The same call may have been recorded since the key was looked up.
                        replayed = await correctClassification.FindReplayAsync(context.Actor, request, cancellationToken);
                        if (replayed is null)
                        {
                            throw;
                        }

                        dossier = replayed;
                    }
                }

                return Map(dossier ?? throw new McpException(
                    "The retained message was not found or has no classification decision to correct."))
                    with { IsReplay = replayed is not null };
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_action",
        Title = "Dismiss, restore or tag retained mail",
        ReadOnly = false,
        Destructive = true,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One mail act on a retained message. dismiss takes the message out of the incoming scopes without classifying or linking it, and restore brings a dismissed message back, both as on the message page; neither touches Outlook, deletes anything or closes an open Unidentified item. response_needed marks a received message the sender is waiting on for an answer from us. The Automation Actor gives a reason, and a message whose tag was removed is left as it is. A member of staff adds the tag as on the Inbox: no reason is kept, an answered message is refused, and a removed tag can be added again. pegasus_mail_list and pegasus_mail_get give each message's responseTag: response_needed, replied, or null for no tag. remove_response_needed is the x on that tag: only a message whose responseTag is response_needed has one, it goes for everyone, and the Automation Actor cannot put it back. The answer says whether the message is marked and whether its tag stands removed. Requires a mcp:-prefixed operation key; nothing here sends mail.")]
    public async Task<MailActionToolResult> ActAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description("dismiss, restore, response_needed or remove_response_needed.")] string action,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("response_needed only: why the message needs a response (1 to 500 characters), from the Automation Actor.")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_action",
            messageId.ToString("D"),
            operationKey,
            async (context, key) =>
            {
                var id = AutomationMcpErrors.RequireId(messageId, "retained message identifier");
                var act = ParseMailAction(action);
                if (act != MailAction.ResponseNeeded && reason is not null)
                {
                    throw new McpException("reason belongs to response_needed.");
                }

                const string notFound = "The retained message was not found.";
                if (act is MailAction.Dismiss or MailAction.Restore)
                {
                    var dismissal = (act == MailAction.Dismiss
                        ? await dismiss.ExecuteAsync(new(id, context.Actor, key), cancellationToken)
                        : await restore.ExecuteAsync(new(id, context.Actor, key), cancellationToken))
                        ?? throw new McpException(notFound);
                    return new MailActionToolResult(
                        id,
                        act == MailAction.Dismiss ? "dismiss" : "restore",
                        dismissal.IsDismissed,
                        dismissal.IsReplay,
                        key);
                }

                var tag = (act == MailAction.ResponseNeeded
                    ? await markResponseNeeded.ExecuteAsync(new(id, context.Actor, reason ?? string.Empty, key), cancellationToken)
                    : await removeResponseNeeded.ExecuteAsync(new(id, context.Actor, key), cancellationToken))
                    ?? throw new McpException(notFound);
                return new MailActionToolResult(
                    id,
                    act == MailAction.ResponseNeeded ? "response_needed" : "remove_response_needed",
                    IsDismissed: null,
                    tag.IsReplay,
                    key)
                {
                    IsResponseNeededMarked = tag.IsMarked,
                    IsResponseNeededRemoved = tag.IsRemoved
                };
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_link_destinations",
        Title = "List link destinations for retained mail",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the Cases and Triage Cases a retained message may be linked to, as the staff Link to case dialog does: without a query, the Cases intake already matched; with a query, a search over reference, registration, claimant and claim number. For a message already linked, a query lists the Cases its link may be changed to, never the one it is linked to, as Change linked Case does. Each destination carries the version pegasus_mail_link_case checks: the Case workflow version, or the Triage version for a Triage Case. Empty when the message cannot be linked.")]
    public async Task<MailToolLinkDestinations> LinkDestinationsAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description("Optional search text; omit it for the matched suggestions.")] string? query = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_link_destinations",
            messageId.ToString("D"),
            async context =>
            {
                var receipt = await RequireReceiptAsync(context, messageId, cancellationToken);
                var items = string.IsNullOrWhiteSpace(query)
                    ? await destinations.GetSuggestedAsync(receipt, context.Actor, cancellationToken)
                    : receipt.CurrentCaseId is null
                        ? await destinations.SearchAsync(receipt, query.Trim(), context.Actor, cancellationToken)
                        : await destinations.SearchToChangeAsync(receipt, query.Trim(), context.Actor, cancellationToken);
                return new MailToolLinkDestinations(
                    messageId,
                    receipt.Version,
                    items.Select(item => new MailToolLinkDestination(
                        item.CaseId,
                        item.Reference,
                        item.Registration,
                        item.Claimant,
                        item.Principal,
                        item.State?.ToString(),
                        item.TriageState?.ToString(),
                        item.IsTriageCase,
                        item.Version)).ToArray(),
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_link_case",
        Title = "Link, unlink or change the Case of retained mail",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One link act on a retained message, as on the staff message page. link (the default) is Link to case: the message joins the Case's or Triage Case's files and, for a Case, takes the classification the Case state gives it. unlink is Unlink: it separates the message from the Case it is linked to, named by caseId. change is Change linked Case: the message is unlinked from its linked Case and linked to caseId in one write, with the one reason for both, so a refused change leaves the message linked. The same key repeating a recorded act returns the message as it stands, with isReplay true; the key with other details is refused. Requires the intake version from pegasus_mail_get, the version of the Case caseId names (from pegasus_mail_link_destinations, or for unlink pegasus_mail_get's linkedCaseVersion), a reason and a mcp:-prefixed operation key; change also takes linkedCaseVersion.")]
    public async Task<MailToolDetail> LinkCaseAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description("link and change: the Case or Triage Case identifier from pegasus_mail_link_destinations; unlink: the Case the message is linked to (pegasus_mail_get's caseId).")] Guid caseId,
        [Description("The message's intake version last read, from pegasus_mail_get.")] long expectedIntakeVersion,
        [Description("The version last read of the Case caseId names: from pegasus_mail_link_destinations, or for unlink pegasus_mail_get's linkedCaseVersion.")] long expectedCaseVersion,
        [Description("Why, for the message's history (1 to 500 characters).")] string reason,
        [Description("Caller idempotency key, prefixed mcp:.")] string operationKey,
        [Description("The edit lease token from pegasus_edit_begin of the Case caseId names; omit it and the tool runs under the Case lease the member of staff you act as already holds (a colleague's lease refuses the call), or else holds that authority for this one command.")] string? caseEditLeaseToken = null,
        [Description("link (the default), unlink or change.")] string? action = null,
        [Description("change only: the linked Case's version from pegasus_mail_get's linkedCaseVersion.")] long? linkedCaseVersion = null,
        [Description("change only: the linked Case's edit lease token from pegasus_edit_begin; omit it and the tool runs under the Case lease the member of staff you act as already holds (a colleague's lease refuses the call), or else holds that authority for this one command.")] string? linkedCaseEditLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_link_case",
            messageId.ToString("D"),
            operationKey,
            (context, key) => AutomationMcpErrors.IntakeRefusalsAsync("pegasus_mail_get", async () =>
            {
                var parsed = ParseLinkAction(action);
                if (parsed != MailLinkAction.Change
                    && (linkedCaseVersion is not null || linkedCaseEditLeaseToken is not null))
                {
                    throw new McpException("linkedCaseVersion and linkedCaseEditLeaseToken belong to change.");
                }

                var receipt = await RequireReceiptAsync(context, messageId, cancellationToken);
                var id = AutomationMcpErrors.RequireId(caseId, "case identifier");
                // Each act answers a repeat of its key before the versions and the leases are
                // looked at: the act itself moved them on.
                var isReplay = parsed switch
                {
                    MailLinkAction.Unlink => await UnlinkAsync(
                        receipt,
                        new(receipt.Id, id, expectedIntakeVersion, expectedCaseVersion,
                            caseEditLeaseToken ?? string.Empty, context.Actor, key, reason),
                        cancellationToken),
                    MailLinkAction.Change => await ChangeLinkedCaseAsync(
                        receipt,
                        new(receipt.Id, id, expectedIntakeVersion, expectedCaseVersion,
                            caseEditLeaseToken ?? string.Empty,
                            linkedCaseVersion ?? throw new McpException("change needs linkedCaseVersion, the linked Case's version from pegasus_mail_get."),
                            linkedCaseEditLeaseToken ?? string.Empty, context.Actor, key, reason),
                        cancellationToken),
                    _ => await LinkAsync(
                        receipt,
                        new(receipt.Id, id, expectedIntakeVersion, expectedCaseVersion,
                            caseEditLeaseToken ?? string.Empty, context.Actor, key, reason),
                        cancellationToken)
                };

                return await ReadDetailAsync(context, messageId, cancellationToken) with { IsReplay = isReplay };
            }),
            cancellationToken);
    }

    /// <summary>Link to case; whether the key had already recorded this link.</summary>
    private async Task<bool> LinkAsync(
        IntakeReceipt receipt,
        LinkIntakeRequest request,
        CancellationToken cancellationToken)
    {
        if (await linkIntake.IsRecordedAsync(request, cancellationToken))
        {
            return true;
        }

        var destination = await destinations.GetAsync(receipt, request.CaseId, request.Actor, cancellationToken)
            ?? throw new McpException("The selected case is not available for association.");
        await RunOnDestinationAsync(
            destination,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            request.Actor,
            request.OperationKey,
            token => linkIntake.ExecuteAsync(request with { EditLeaseToken = token }, cancellationToken),
            cancellationToken);
        return false;
    }

    /// <summary>
    /// Unlink, as the message page runs it: the message must be at the version
    /// read and linked to the Case named, whose authority row gives the lease
    /// to hold (a Triage Case's Triage edit scope, a Case's edit lease).
    /// Returns whether the key had already recorded this unlink.
    /// </summary>
    private async Task<bool> UnlinkAsync(
        IntakeReceipt receipt,
        ReverseIntakeLinkRequest request,
        CancellationToken cancellationToken)
    {
        if (await reverseLink.IsRecordedAsync(request, cancellationToken))
        {
            return true;
        }

        if (receipt.Version != request.ExpectedIntakeVersion || receipt.CurrentCaseId != request.CaseId)
        {
            throw new IntakeVersionConflictException();
        }

        var current = await destinations.GetAuthorityAsync(request.CaseId, request.Actor, cancellationToken)
            ?? throw new IntakeVersionConflictException();
        await RunOnDestinationAsync(
            current,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            request.Actor,
            request.OperationKey,
            token => reverseLink.ExecuteAsync(request with { EditLeaseToken = token }, cancellationToken),
            cancellationToken);
        return false;
    }

    /// <summary>
    /// Change linked Case: the unlink and the link are one write with the one
    /// reason, each under its own edit authority and keeping its own history
    /// entry, so the message is never left with no Case. Returns whether the
    /// key had already recorded this change.
    /// </summary>
    private async Task<bool> ChangeLinkedCaseAsync(
        IntakeReceipt receipt,
        ChangeIntakeLinkRequest request,
        CancellationToken cancellationToken)
    {
        if (await linkIntake.IsChangeRecordedAsync(request, cancellationToken))
        {
            return true;
        }

        if (receipt.Version != request.ExpectedIntakeVersion || receipt.CurrentCaseId is not { } currentCaseId)
        {
            throw new IntakeVersionConflictException();
        }

        // A message the policy does not let be linked is refused before
        // anything is held.
        if (!IntakeAssociationDestinationPolicy.CanOfferToChange(receipt))
        {
            throw new McpException(OperatorLabels.IntakeCannotBecomeCaseReason(receipt.Decision));
        }

        var actor = request.Actor;
        var target = request.CaseId != currentCaseId
            ? await destinations.GetAuthorityAsync(request.CaseId, actor, cancellationToken)
            : null;
        if (target is null)
        {
            throw new McpException("The selected case is not available for association.");
        }

        var current = await destinations.GetAuthorityAsync(currentCaseId, actor, cancellationToken)
            ?? throw new IntakeVersionConflictException();
        await RunOnDestinationAsync(
            target,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            actor,
            IntakeLinkChangeKeys.Link(request.OperationKey),
            targetToken => RunOnDestinationAsync(
                current,
                request.ExpectedLinkedCaseVersion,
                request.LinkedCaseEditLeaseToken,
                actor,
                IntakeLinkChangeKeys.Unlink(request.OperationKey),
                currentToken => linkIntake.ChangeAsync(
                    request with { EditLeaseToken = targetToken, LinkedCaseEditLeaseToken = currentToken },
                    cancellationToken),
                cancellationToken),
            cancellationToken);
        return false;
    }

    /// <summary>
    /// Runs one association command under the destination's edit authority: a
    /// presented token unchanged, or the authority held for this one command (a
    /// Triage Case's Triage edit scope, a Case's edit lease).
    /// </summary>
    private Task<bool> RunOnDestinationAsync(
        IntakeAssociationDestination destination,
        long expectedVersion,
        string? heldToken,
        ActionActor actor,
        string key,
        Func<string, Task> command,
        CancellationToken cancellationToken)
    {
        Func<string, Task<bool>> run = async token =>
        {
            await command(token);
            return true;
        };
        return leases.RunDestinationAsync(destination, expectedVersion, heldToken, actor, key, run, cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_attachment_text",
        Title = "Read an attachment's extracted text",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Read-only. Returns the text the intake reader extracted from one attachment of a retained message (a PDF's text layer or a Word document's text, or, for a scanned PDF with no text layer, the text intake's OCR read from it), cut at maximumCharacters with isTruncated set; text is null when neither produced any, as for an image or a scan not yet read. attachmentOrdinal is the attachment's position in pegasus_mail_get's attachments list, from 0. The text is content from outside the firm. Nothing is written and no bytes are returned.")]
    public async Task<MailToolAttachmentText> AttachmentTextAsync(
        [Description(MessageIdDescription)] Guid messageId,
        [Description("The attachment's position in pegasus_mail_get's attachments list, from 0.")] int attachmentOrdinal,
        [Description("Characters to return, 1 to 20000.")] int maximumCharacters = GetRetainedMailAttachmentText.MaximumCharacters,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_attachment_text",
            messageId.ToString("D"),
            async context =>
            {
                var id = AutomationMcpErrors.RequireId(messageId, "retained message identifier");
                var text = await attachmentText.ExecuteAsync(
                    context.Actor, id, attachmentOrdinal, maximumCharacters, cancellationToken)
                    ?? throw new McpException("The retained message was not found.");
                return new MailToolAttachmentText(
                    id,
                    text.AttachmentOrdinal,
                    text.FileName,
                    text.MediaType,
                    text.Text,
                    text.IsTruncated,
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_photo_registrations",
        Title = "Read the plate reads recorded for a message's photographs",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Read-only. Returns the plate reads the Worker recorded for a retained message's photographs when it arrived (the photographs inside a mailed PDF and those attached beside it, and a Triage request's photographs), and the one registration they agree on at the accepted automatic bar: state read, none (nothing read, or not read) or disagree. No image is read or returned and nothing is written.")]
    public async Task<MailToolPhotoRegistrations> PhotoRegistrationsAsync(
        [Description(MessageIdDescription)] Guid messageId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_photo_registrations",
            messageId.ToString("D"),
            async context =>
            {
                var id = AutomationMcpErrors.RequireId(messageId, "retained message identifier");
                var reads = await photoRegistrations.ExecuteAsync(context.Actor, id, cancellationToken)
                    ?? throw new McpException("The retained message was not found.");
                return new MailToolPhotoRegistrations(
                    id,
                    reads.State switch
                    {
                        RetainedMailPhotoReadState.Read => "read",
                        RetainedMailPhotoReadState.Disagree => "disagree",
                        _ => "none"
                    },
                    reads.Registration,
                    reads.ReadRegistrations,
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    private async Task<MailToolDetail> ReadDetailAsync(
        AutomationActorContext context,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var detail = await getRetainedMail.ExecuteAsync(
            context.Actor,
            AutomationMcpErrors.RequireId(messageId, "retained message identifier"),
            cancellationToken)
            ?? throw new McpException("The retained message was not found.");
        var receipt = detail.Summary.IntakeReceiptId is { } receiptId
            ? await getIntake.ExecuteAsync(new(receiptId, context.Actor), cancellationToken)
            : null;
        // The linked Case's version, from its authority row, as the message
        // page reads it to unlink or change the link.
        var linked = receipt?.CurrentCaseId is { } linkedCaseId
            ? await destinations.GetAuthorityAsync(linkedCaseId, context.Actor, cancellationToken)
            : null;
        return new MailToolDetail(
            Map(detail.Summary),
            MailListCodes.FolderCode(detail.Folder),
            detail.ToAddresses,
            detail.CcAddresses,
            detail.BodyPlainText,
            detail.FreshBodyPlainText,
            detail.Attachments.Select(item => new MailToolAttachment(
                item.FileName,
                item.MediaType,
                item.ContentLength)).ToArray(),
            detail.Thread.Select(item => new MailToolThreadEntry(
                item.Id,
                item.SenderDisplayName,
                item.SenderAddress,
                item.Subject,
                item.ReceivedAtUtc,
                MailListCodes.FolderCode(item.Folder))).ToArray(),
            detail.ClassificationOutcome?.ToString(),
            detail.RouteDisposition?.ToString(),
            detail.Classification is { } dossier ? Map(dossier) : null,
            receipt?.Version,
            receipt is not null && IntakeAssociationDestinationPolicy.CanOffer(receipt),
            receipt is not null && IntakeAssociationDestinationPolicy.CanOfferToChange(receipt),
            linked?.Version,
            context.TraceIdentifier,
            receipt?.CurrentCaseId is { } caseId
                ? await imageFilings.FilesAlreadyHeldAsync([receipt.Id], caseId, cancellationToken)
                : []);
    }

    /// <summary>
    /// The intake receipt a retained message became, as the staff message page
    /// reads it for linking.
    /// </summary>
    private async Task<IntakeReceipt> RequireReceiptAsync(
        AutomationActorContext context,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        var detail = await getRetainedMail.ExecuteAsync(
            context.Actor,
            AutomationMcpErrors.RequireId(messageId, "retained message identifier"),
            cancellationToken)
            ?? throw new McpException("The retained message was not found.");
        return (detail.Summary.IntakeReceiptId is { } receiptId
                ? await getIntake.ExecuteAsync(new(receiptId, context.Actor), cancellationToken)
                : null)
            ?? throw new McpException("The retained message has no received item to link.");
    }

    private static MailLinkAction ParseLinkAction(string? action) => action?.Trim() switch
    {
        null or "" or "link" => MailLinkAction.Link,
        "unlink" => MailLinkAction.Unlink,
        "change" => MailLinkAction.Change,
        _ => throw new McpException("action must be link, unlink or change.")
    };

    private enum MailAction
    {
        Dismiss,
        Restore,
        ResponseNeeded,
        RemoveResponseNeeded
    }

    private static MailAction ParseMailAction(string? action) => action?.Trim() switch
    {
        "dismiss" => MailAction.Dismiss,
        "restore" => MailAction.Restore,
        "response_needed" => MailAction.ResponseNeeded,
        "remove_response_needed" => MailAction.RemoveResponseNeeded,
        _ => throw new McpException("action must be dismiss, restore, response_needed or remove_response_needed.")
    };

    private static MailToolSummary Map(RetainedMailSummary summary) => new(
        summary.Id,
        summary.MailboxId.ToString("D"),
        summary.MailboxAddress,
        summary.SenderAddress,
        summary.SenderDisplayName,
        summary.EffectiveSenderAddress,
        summary.Subject,
        summary.BodyExcerpt,
        summary.ReceivedAtUtc,
        summary.IsRead,
        summary.AttachmentCount,
        summary.ProcessingOutcome?.ToString(),
        summary.IntakeReceiptId,
        summary.CaseId,
        summary.CaseReference,
        summary.IsTriageCase,
        summary.Classification is { } classification ? Map(classification) : null,
        summary.ClassificationActor)
    {
        ImageIntakeId = summary.ImageIntakeId,
        ImageIntakeReference = summary.ImageIntakeReference,
        ImageIntakeState = summary.ImageIntakeState?.ToString(),
        ResponseTag = summary.ResponseTag switch
        {
            RetainedMailResponseTag.ResponseNeeded => "response_needed",
            RetainedMailResponseTag.Replied => "replied",
            _ => null
        },
        RetainedAtUtc = summary.RetainedAtUtc
    };

    private static MailToolClassification Map(MailClassificationDossier dossier) => new(
        dossier.Version,
        Map(dossier.Current),
        dossier.CurrentActor,
        dossier.CurrentDecidedAtUtc,
        dossier.History.Select(entry => new MailToolCorrectionHistoryEntry(
            entry.Version,
            Map(entry.Before),
            Map(entry.After),
            entry.Actor,
            entry.Reason,
            entry.CorrectedAtUtc)).ToArray(),
        MailClassificationSelection.TypeSelectOptions);

    private static MailToolClassificationResult Map(MailClassificationResult result) => new(
        result.Outcome.ToString(),
        result.Category is { } category ? MailCategories.Code(category) : null,
        result.Predicates.Select(predicate => new MailToolPredicate(
            predicate.Key,
            predicate.Matched,
            predicate.Detail)).ToArray(),
        result.Reason,
        result.PolicyKey,
        result.PolicyVersion,
        result.CaseType?.ToString(),
        result.IsReplyContext);
}
