using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.WhatsApp;

/// <summary>
/// The <c>/WhatsApp</c> operational viewer (v56 Stage 2, PR P6a): chat list,
/// thread, receipts, members, shared evidence viewer, and manual Case linking
/// and unlinking. Absent (404) when no WhatsApp reader is configured.
/// Authorisation and refusals stay in Core.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class IndexModel(
    WhatsAppBridgeSettings whatsAppBridge,
    ReadWhatsAppChats readChats,
    LinkWhatsAppMessagesToCase linkMessages,
    UnlinkWhatsAppMessageFromCase unlinkMessage,
    MarkWhatsAppMessagesNoCase markMessages,
    SendWhatsAppMessagesToImageIntake sendToImageIntake,
    FileWhatsAppMediaToCase fileMedia,
    IWhatsAppCaseActionLinks caseActionLinks,
    RecordWhatsAppCaseChase recordCaseChase,
    OpenWhatsAppCaseQuery openCaseQuery,
    OneCommandEdit oneCommandEdit,
    ICaseWorkflowQueries caseWorkflows,
    IGetCaseKind getCaseKind,
    IGetCasePageFrame getCasePageFrame,
    IDescribeCaseEditAuthorityHolder describeEditAuthorityHolder,
    DecideWhatsAppChatContactLink decideContactLink,
    SetWhatsAppChatFileIntake setFileIntake,
    ISearchCases searchCases,
    IContactDirectoryQueries contactDirectory,
    TimeProvider clock,
    IWhatsAppBridgeStates? bridgeStates = null) : StaffPageModel
{
    public const int DefaultChatTake = 50;
    public const int DefaultMessageTake = 50;
    private const int MaximumCookieNoticeBytes = 1500;

    [BindProperty(SupportsGet = true)]
    public WhatsAppChatScope Scope { get; set; } = WhatsAppChatScope.All;

    [BindProperty(SupportsGet = true)]
    public WhatsAppContactFilter Contact { get; set; } = WhatsAppContactFilter.Any;

    [BindProperty(SupportsGet = true)]
    public string? Category { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? ChatId { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? MessageId { get; set; }

    [BindProperty(SupportsGet = true)]
    public int ChatSkip { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTimeOffset? BeforeUtc { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? BeforeId { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    [TempData]
    public string? WarningMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    [TempData]
    public Guid? RetryFileCaseId { get; set; }

    [TempData]
    public string? RetryFileMessageIds { get; set; }

    private string? _inPlaceWarningMessage;
    private string? _inPlaceErrorMessage;
    private Guid? _inPlaceRetryFileCaseId;
    private List<Guid> _inPlaceRetryFileMessageIds = [];

    public string? DisplayWarningMessage => _inPlaceWarningMessage ?? WarningMessage;
    public string? DisplayErrorMessage => _inPlaceErrorMessage ?? ErrorMessage;
    public Guid? DisplayRetryFileCaseId => _inPlaceRetryFileCaseId ?? RetryFileCaseId;
    public IReadOnlyList<Guid> DisplayRetryFileMessageIds =>
        _inPlaceRetryFileMessageIds.Count > 0
            ? _inPlaceRetryFileMessageIds
            : ParseRetryIds(RetryFileMessageIds);

    public WhatsAppChatPage ChatPage { get; private set; } = new([], 0);
    public WhatsAppSuggestedLinkPage SuggestedLinkPage { get; private set; } = new([], 0);
    public bool IsSuggestedLinksScope => Scope == WhatsAppChatScope.SuggestedLinks;
    public WhatsAppThread? SelectedThread { get; private set; }
    public IReadOnlyList<WhatsAppThreadMessage> ChronologicalMessages { get; private set; } = [];
    public IReadOnlyList<WhatsAppThreadItem> ThreadItems { get; private set; } = [];
    public IReadOnlyList<WhatsAppThreadGroup> ThreadGroups { get; private set; } = [];
    public IReadOnlyDictionary<Guid, CaseWorkflowRecord?> LinkedCaseWorkflows { get; private set; } =
        new Dictionary<Guid, CaseWorkflowRecord?>();
    public WhatsAppBridgeState? BridgeState { get; private set; }
    public DateTimeOffset NowUtc { get; private set; }
    public bool HasActiveFilters =>
        Scope != WhatsAppChatScope.All
        || Contact != WhatsAppContactFilter.Any
        || !string.IsNullOrEmpty(Category)
        || !string.IsNullOrWhiteSpace(Search);
    public bool IsEmptyDeployment => !HasActiveFilters && ChatSkip == 0 && ChatPage.Total == 0;
    public bool HasPreviousChats => ChatSkip > 0;
    public bool HasMoreChats => IsSuggestedLinksScope
        ? ChatSkip + SuggestedLinkPage.Links.Count < SuggestedLinkPage.Total
        : ChatSkip + ChatPage.Chats.Count < ChatPage.Total;
    public bool IsViewingMessageWindow { get; private set; }
    public bool IsViewingEarlierPage => (BeforeUtc is not null && BeforeId is not null) || IsViewingMessageWindow;
    public bool HasEarlierMessages { get; private set; }
    public DateTimeOffset? OldestMessageUtc { get; private set; }
    public Guid? OldestMessageId { get; private set; }
    public bool CanManageContacts { get; private set; }
    public ActionDialogFailure? DialogFailure { get; private set; }

    public sealed record ActionDialogFailure(
        string Kind, Guid CaseId, string CaseReference, Guid MessageId, string Error,
        string? Recipient, string? Outcome, string? Content, string? QueryCategory = null);

    public static IReadOnlyList<WhatsAppChatScope> AvailableScopes { get; } =
    [
        WhatsAppChatScope.All,
        WhatsAppChatScope.NeedsCase,
        WhatsAppChatScope.Unread,
        WhatsAppChatScope.Groups,
        WhatsAppChatScope.Direct,
        WhatsAppChatScope.SuggestedLinks
    ];

    public static IReadOnlyList<WhatsAppContactFilter> AvailableContactFilters { get; } =
    [
        WhatsAppContactFilter.Any,
        WhatsAppContactFilter.Principal,
        WhatsAppContactFilter.ClaimSource,
        WhatsAppContactFilter.Repairer,
        WhatsAppContactFilter.Suggested,
        WhatsAppContactFilter.NoContact
    ];

    public static IReadOnlyList<string?> AvailableCategories { get; } =
    [
        null,
        WhatsAppAuditCategories.CeInternal,
        WhatsAppAuditCategories.Private,
        WhatsAppAuditCategories.All
    ];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        NowUtc = clock.GetUtcNow();
        ChatSkip = Math.Max(ChatSkip, 0);
        Category = string.IsNullOrWhiteSpace(Category) ? null : Category.Trim();
        CanManageContacts = StaffAuthorization.IsAuthorized(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);

        try
        {
            IReadOnlyList<WhatsAppBridgeState> recorded = bridgeStates is null ? [] : await bridgeStates.ListAsync(cancellationToken);
            var readers = WhatsAppBridgeHealthPolicy.ResolveReaders(whatsAppBridge.Directory.ReaderIds, recorded, NowUtc);
            BridgeState = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(readers)?.State;

            var query = new WhatsAppChatQuery(Scope, Search, ChatSkip, DefaultChatTake, Contact, Category);
            Guid? defaultChatId;
            if (IsSuggestedLinksScope)
            {
                SuggestedLinkPage = await readChats.ListSuggestedLinksAsync(actor, query, cancellationToken);
                if (SuggestedLinkPage.Links.Count == 0 && SuggestedLinkPage.Total > 0 && ChatSkip > 0)
                {
                    ChatSkip = ((SuggestedLinkPage.Total - 1) / DefaultChatTake) * DefaultChatTake;
                    SuggestedLinkPage = await readChats.ListSuggestedLinksAsync(
                        actor, query with { Skip = ChatSkip }, cancellationToken);
                }

                defaultChatId = SuggestedLinkPage.Links.Count > 0 ? SuggestedLinkPage.Links[0].ChatId : (Guid?)null;
            }
            else
            {
                ChatPage = await readChats.ListAsync(actor, query, cancellationToken);
                defaultChatId = ChatPage.Chats.Count > 0 ? ChatPage.Chats[0].ChatId : (Guid?)null;
            }

            var targetChatId = ChatId ?? defaultChatId;
            if (targetChatId is { } id && id != Guid.Empty)
            {
                ChatId = id;
                // Request one extra message so HasEarlierMessages is exact (never false-positive at 50).
                var page = new WhatsAppPage(BeforeUtc, BeforeId, DefaultMessageTake + 1);
                var raw = await readChats.ThreadAsync(actor, id, page, cancellationToken);
                if (raw is not null)
                {
                    HasEarlierMessages = raw.Messages.Count > DefaultMessageTake;
                    var slice = HasEarlierMessages ? raw.Messages.Take(DefaultMessageTake).ToList() : raw.Messages;
                    var chronological = slice.AsEnumerable().Reverse().ToList();
                    // When jumping directly to a specific message (for example from a Case query row),
                    // fall back to a window around it if it is older than the newest page.
                    if (MessageId is { } targetMessageId
                        && targetMessageId != Guid.Empty
                        && BeforeUtc is null
                        && !chronological.Any(item => item.Message.MessageId == targetMessageId))
                    {
                        var window = await readChats.WindowAsync(
                            actor,
                            targetMessageId,
                            WhatsAppMessageWindow.MaximumSide,
                            WhatsAppMessageWindow.MaximumSide,
                            cancellationToken);
                        if (window is not null && window.ChatId == id && window.Messages.Count > 0)
                        {
                            chronological = [.. window.Messages];
                            slice = [.. window.Messages.AsEnumerable().Reverse()];
                            HasEarlierMessages = true;
                            IsViewingMessageWindow = true;
                        }
                    }

                    SelectedThread = new WhatsAppThread(raw.Header, slice);
                    if (chronological.Count > 0)
                    {
                        var oldest = chronological[0].Message;
                        OldestMessageUtc = oldest.TimestampUtc;
                        OldestMessageId = oldest.MessageId;
                    }

                    ChronologicalMessages = chronological;
                    ThreadItems = BuildThreadItems(ChronologicalMessages, raw.Header.Chat.Name);
                    ThreadGroups = BuildThreadGroups(ThreadItems, raw.Header.Chat.Name);
                    LinkedCaseWorkflows = await LoadLinkedCaseWorkflowsAsync(ChronologicalMessages, cancellationToken);
                }
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return Page();
    }

    public async Task<IActionResult> OnGetCaseOptionsAsync(string? q, CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var trimmed = q?.Trim();
        var items = string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 300
            ? []
            : (await searchCases.ExecuteAsync(
                new(actor, new CaseSearchFilters(Query: trimmed, IncludeTriage: true), PageSize: 10),
                cancellationToken)).Items;

        return Partial(
            "Shared/_CaseOptions",
            new CaseOptions(
                [.. items.Select(item => new CaseOption(item.Reference, item.Registration, item.Claimant))],
                "wa-link-case-option",
                Url.Page("/WhatsApp/Index")!,
                "caseReference"));
    }

    public async Task<IActionResult> OnPostLinkMessagesAsync(
        string? caseReference,
        Guid[]? messageIds,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var trimmedRef = caseReference?.Trim();
        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (string.IsNullOrWhiteSpace(trimmedRef) || ids.Length == 0 || ids.Length > LinkWhatsAppMessagesToCase.MaximumMessages)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, ids, cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        var matched = await readChats.CaseByReferenceAsync(actor, trimmedRef, cancellationToken);
        if (matched is null)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.CaseNotFound);
            return RedirectToCurrent();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var result = await linkMessages.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, matched.CaseId, ids, reason, key),
                cancellationToken);
            var deleted = result.Messages.Count(item => item.Outcome == WhatsAppLinkMessageOutcome.Revoked);
            if (deleted > 0)
            {
                WarningMessage = $"{OperatorLabels.WhatsApp.LinkedTo(matched.Reference)} {OperatorLabels.WhatsApp.DeletedMessagesNotice(deleted)}";
            }
            else
            {
                StatusMessage = OperatorLabels.WhatsApp.LinkedTo(matched.Reference);
            }
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnPostUnlinkMessageAsync(
        Guid caseId,
        Guid messageId,
        string? caseReference,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await unlinkMessage.ExecuteAsync(
                new WhatsAppManualCaseUnlink(actor, caseId, messageId, reason, key),
                cancellationToken);
            StatusMessage = string.IsNullOrWhiteSpace(caseReference)
                ? OperatorLabels.WhatsApp.UnlinkedFromThisCase
                : OperatorLabels.WhatsApp.UnlinkedFrom(caseReference) + ".";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    private async Task<bool> AreSelectedChatMessagesAsync(ActionActor actor, Guid[] ids, CancellationToken cancellationToken)
    {
        if (ChatId is null || ChatId == Guid.Empty || ids.Length == 0) return false;
        var found = await readChats.ActionTargetsAsync(actor, ids, cancellationToken);
        return found.Count == ids.Length && found.All(item => item.ChatId == ChatId);
    }

    public async Task<IActionResult> OnPostMarkMessagesAsync(
        WhatsAppTriageDecision decision,
        Guid[]? messageIds,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0 || ids.Length > MarkWhatsAppMessagesNoCase.MaximumMessages || !Enum.IsDefined(decision))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, ids, cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var outcomes = await markMessages.ExecuteAsync(
                new WhatsAppMarkNoCase(actor, ids, decision, reason, key),
                cancellationToken);
            var (noticeText, isWarning) = OperatorLabels.WhatsApp.MarkOutcomeNotice(decision, outcomes);
            if (isWarning)
            {
                WarningMessage = noticeText;
            }
            else
            {
                StatusMessage = noticeText;
            }
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    /// <summary>
    /// Sends the selected received pictures of the open chat to Image Intake as
    /// one set. Authority, eligibility and the claim are Core's and the burst
    /// store's; the Worker files the claim.
    /// </summary>
    public async Task<IActionResult> OnPostSendToImageIntakeAsync(
        Guid[]? messageIds,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0 || ids.Length > SendWhatsAppMessagesToImageIntake.MaximumMessages)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, ids, cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        try
        {
            var outcomes = await sendToImageIntake.ExecuteAsync(
                new WhatsAppSendToImageIntake(
                    actor,
                    ChatId!.Value,
                    ids,
                    string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim()),
                cancellationToken);
            var (noticeText, isWarning) = OperatorLabels.WhatsApp.SendToImageIntakeNotice(outcomes);
            if (isWarning)
            {
                WarningMessage = noticeText;
            }
            else
            {
                StatusMessage = noticeText;
            }
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnPostFileToCaseAsync(
        Guid caseId,
        Guid[]? messageIds,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework))
        {
            return Forbid();
        }

        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (caseId == Guid.Empty || ids.Length == 0 || ids.Length > LinkWhatsAppMessagesToCase.MaximumMessages)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, ids, cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        var workflow = await caseWorkflows.GetAsync(caseId, cancellationToken);
        if (workflow is null)
        {
            ErrorMessage = await getCaseKind.ExecuteAsync(caseId, cancellationToken) == CaseType.Triage
                ? OperatorLabels.WhatsApp.CaseCannotTakeFilesFromWhatsApp
                : OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.CaseNotFound);
            return RedirectToCurrent();
        }

        if (!LinkWhatsAppMessagesAndFileReadyMedia.CanFileToCase(workflow))
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseCannotTakeFilesFromWhatsApp;
            return RedirectToCurrent();
        }

        var caseRef = workflow.Identity.Reference;
        var outcomes = new List<WhatsAppReadyFileOutcome>(ids.Length);
        var remainingRetryIds = new List<Guid>();
        var stoppedByLease = false;
        var stoppedByCaseState = false;
        Exception? leaseStopException = null;
        var currentWorkflow = workflow;
        var refreshWorkflow = false;
        var baseKey = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
        var fileIndex = 0;

        try
        {
            foreach (var messageId in ids)
            {
                var linked = await caseActionLinks.ReadAsync(caseId, messageId, cancellationToken);
                if (linked is null)
                {
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.NotOnCase, null, null, null));
                    continue;
                }

                if (linked.PromotedCaseDocumentId is { } earlier)
                {
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.AlreadyFiled, null, earlier, null, linked.FileName));
                    continue;
                }

                if (linked.Revoked || linked.StagedBlobKey is null || linked.MimeType is null)
                {
                    outcomes.Add(new(
                        messageId,
                        LinkWhatsAppMessagesAndFileReadyMedia.ClassifyUnheldFile(linked),
                        null,
                        null,
                        null,
                        linked.FileName));
                    continue;
                }

                var target = InstructionEvidenceImages.IsImage(linked.MimeType.Trim())
                    ? WhatsAppFileTarget.Image
                    : WhatsAppFileTarget.Document;

                if (stoppedByLease)
                {
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null, linked.FileName));
                    remainingRetryIds.Add(messageId);
                    continue;
                }

                if (stoppedByCaseState)
                {
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null, linked.FileName));
                    continue;
                }

                if (refreshWorkflow)
                {
                    currentWorkflow = await caseWorkflows.GetAsync(caseId, cancellationToken);
                    if (!LinkWhatsAppMessagesAndFileReadyMedia.CanFileToCase(currentWorkflow))
                    {
                        stoppedByCaseState = true;
                        outcomes.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null, linked.FileName));
                        continue;
                    }

                    refreshWorkflow = false;
                }

                try
                {
                    var fileKey = LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(caseId, messageId);
                    var leaseKey = OneCommandEditAuthority.DeriveOperationKey(
                        baseKey,
                        string.Create(CultureInfo.InvariantCulture, $":f{fileIndex++}"));
                    var filing = await oneCommandEdit.RunAsync(
                        caseId,
                        isTriageCase: false,
                        currentWorkflow!.Version,
                        actor,
                        leaseKey,
                        claim => fileMedia.ExecuteAsync(
                            new WhatsAppFileToCase(actor, caseId, messageId, target, fileKey, claim.Version, claim.Token),
                            cancellationToken),
                        cancellationToken);
                    if (filing.DocumentOccurrenceId is null)
                    {
                        // A stale selection can include a picture just filed
                        // elsewhere. Its one-command lease has ended too.
                        refreshWorkflow = true;
                        continue;
                    }
                    outcomes.Add(filing.AlreadyFiled
                        ? new(messageId, WhatsAppReadyFileState.AlreadyFiled, target, filing.DocumentOccurrenceId, null, linked.FileName)
                        : new(messageId, WhatsAppReadyFileState.Filed, target, filing.DocumentOccurrenceId, null, linked.FileName));
                    if (!filing.AlreadyFiled)
                    {
                        refreshWorkflow = true;
                    }
                }
                catch (WhatsAppCaseLinkException ex)
                {
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.Refused, target, null, ex.Error, linked.FileName));
                }
                catch (Exception ex) when (ex is CaseEditLeaseConflictException or CaseEditLeaseExpiredException or CaseVersionConflictException)
                {
                    stoppedByLease = true;
                    leaseStopException = ex;
                    outcomes.Add(new(messageId, WhatsAppReadyFileState.NotTried, target, null, null, linked.FileName));
                    remainingRetryIds.Add(messageId);
                }
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        if (outcomes.Count == 0)
        {
            return RedirectToCurrent();
        }
        if (outcomes.All(item => item.State == WhatsAppReadyFileState.NotOnCase))
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.LinkNotFound);
            return RedirectToCurrent();
        }

        var filedCount = outcomes.Count(item => item.State == WhatsAppReadyFileState.Filed);

        if (stoppedByLease && leaseStopException is not null)
        {
            var leaseReason = await DescribeCaseLeaseConflictAsync(caseId, caseRef, actor, leaseStopException, cancellationToken);
            if (leaseStopException is CaseVersionConflictException)
            {
                var prefix = filedCount > 0 ? OperatorLabels.WhatsApp.FileToCaseOutcomeNotice(caseRef, outcomes).Text + " " : string.Empty;
                return await RespondWithNoticeAsync(
                    isError: filedCount == 0, isWarning: filedCount > 0, prefix + leaseReason,
                    retryCaseId: null, retryIds: [], cancellationToken);
            }
            if (filedCount == 0)
            {
                return await RespondWithNoticeAsync(
                    isError: true,
                    isWarning: false,
                    leaseReason,
                    caseId,
                    remainingRetryIds,
                    cancellationToken);
            }

            var totalReady = filedCount + remainingRetryIds.Count;
            var midBatchText = OperatorLabels.WhatsApp.FileToCaseMidBatchStopNotice(
                caseRef, filedCount, totalReady, leaseReason);
            return await RespondWithNoticeAsync(
                isError: false,
                isWarning: true,
                midBatchText,
                caseId,
                remainingRetryIds,
                cancellationToken);
        }

        if (stoppedByCaseState)
        {
            if (filedCount == 0)
            {
                ErrorMessage = OperatorLabels.WhatsApp.CaseCannotTakeFilesFromWhatsApp;
                return RedirectToCurrent();
            }

            var (filedSummary, _) = OperatorLabels.WhatsApp.FileToCaseOutcomeNotice(caseRef, outcomes);
            return await RespondWithNoticeAsync(
                isError: false,
                isWarning: true,
                $"{filedSummary} {OperatorLabels.WhatsApp.CaseCannotTakeFilesFromWhatsApp}",
                retryCaseId: null,
                retryIds: [],
                cancellationToken);
        }

        var (noticeText, isWarning) = OperatorLabels.WhatsApp.FileToCaseOutcomeNotice(caseRef, outcomes);
        if (isWarning)
        {
            return await RespondWithNoticeAsync(
                isError: false,
                isWarning: true,
                noticeText,
                retryCaseId: null,
                retryIds: [],
                cancellationToken);
        }

        StatusMessage = noticeText;
        return RedirectToCurrent();
    }

    private async Task<IActionResult> ShowActionFailureAsync(
        string kind, Guid caseId, string? caseReference, Guid messageId, string error,
        string? recipient, string? outcome, string? content, CancellationToken cancellationToken,
        string? queryCategory = null)
    {
        DialogFailure = new(kind, caseId, caseReference ?? string.Empty, messageId, error, recipient, outcome, content, queryCategory);
        var page = await OnGetAsync(cancellationToken);
        if (DialogFailure is { CaseReference.Length: 0 } failure)
        {
            var reference = ChronologicalMessages.SelectMany(item => item.Message.Cases)
                .FirstOrDefault(item => item.CaseId == caseId)?.CaseReference;
            DialogFailure = failure with { CaseReference = reference ?? string.Empty };
        }
        return page;
    }

    public async Task<IActionResult> OnPostRecordChaseAsync(
        Guid caseId,
        Guid messageId,
        string? targetParty,
        string? outcome,
        string? note,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework))
        {
            return Forbid();
        }

        if (caseId == Guid.Empty
            || messageId == Guid.Empty
            || string.IsNullOrWhiteSpace(targetParty)
            || string.IsNullOrWhiteSpace(outcome))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, [messageId], cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        var workflow = await caseWorkflows.GetAsync(caseId, cancellationToken);
        if (workflow is null)
        {
            var error = await getCaseKind.ExecuteAsync(caseId, cancellationToken) == CaseType.Triage
                ? OperatorLabels.ActionNotApplied
                : OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.CaseNotFound);
            return await ShowActionFailureAsync("chase", caseId, null, messageId, error, targetParty, outcome, note, cancellationToken);
        }

        var caseRef = workflow.Identity.Reference;
        var existingLink = await caseActionLinks.ReadAsync(caseId, messageId, cancellationToken);
        if (existingLink is null)
        {
            return await ShowActionFailureAsync("chase", caseId, caseRef, messageId,
                OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.LinkNotFound), targetParty, outcome, note, cancellationToken);
        }

        if (existingLink.CaseManualChaseId is not null)
        {
            return await ShowActionFailureAsync("chase", caseId, caseRef, messageId,
                OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.AlreadyRecorded), targetParty, outcome, note, cancellationToken);
        }

        var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
        var trimmedTarget = targetParty.Trim();
        var trimmedOutcome = outcome.Trim();
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

        try
        {
            await oneCommandEdit.RunAsync(
                caseId,
                isTriageCase: false,
                workflow.Version,
                actor,
                OneCommandEditAuthority.DeriveOperationKey(key, ":lease"),
                claim => recordCaseChase.ExecuteAsync(
                    new WhatsAppChaseOnMessage(
                        messageId,
                        new ManualChaseRecord(
                            caseId,
                            claim.Version,
                            claim.Token,
                            actor,
                            key,
                            RecordWhatsAppCaseChase.Channel,
                            trimmedTarget,
                            clock.GetUtcNow(),
                            trimmedOutcome,
                            trimmedNote)),
                    cancellationToken),
                cancellationToken);
            StatusMessage = OperatorLabels.WhatsApp.ChaseRecordedOn(caseRef);
        }
        catch (WhatsAppCaseLinkException ex)
        {
            return await ShowActionFailureAsync("chase", caseId, caseRef, messageId,
                OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error), targetParty, outcome, note, cancellationToken);
        }
        catch (Exception ex) when (ex is CaseEditLeaseConflictException or CaseEditLeaseExpiredException or CaseVersionConflictException)
        {
            var error = await DescribeCaseLeaseConflictAsync(caseId, caseRef, actor, ex, cancellationToken);
            return await ShowActionFailureAsync("chase", caseId, caseRef, messageId, error, targetParty, outcome, note, cancellationToken);
        }
        catch (InvalidOperationException ex) when (IsKnownManualChaseRefusal(ex.Message))
        {
            return await ShowActionFailureAsync("chase", caseId, caseRef, messageId, ex.Message, targetParty, outcome, note, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnPostOpenQueryAsync(
        Guid caseId,
        Guid messageId,
        string? details,
        string? operationKey,
        string? queryCategory = null,
        string? categoryType = null,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework))
        {
            return Forbid();
        }

        if (caseId == Guid.Empty || messageId == Guid.Empty)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        if (!await AreSelectedChatMessagesAsync(actor, [messageId], cancellationToken))
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        var workflow = await caseWorkflows.GetAsync(caseId, cancellationToken);
        if (workflow is null)
        {
            var error = await getCaseKind.ExecuteAsync(caseId, cancellationToken) == CaseType.Triage
                ? OperatorLabels.ActionNotApplied
                : OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.CaseNotFound);
            return await ShowActionFailureAsync("query", caseId, null, messageId, error, null, null, details, cancellationToken, queryCategory);
        }

        var caseRef = workflow.Identity.Reference;
        if (!CaseWorkspaceLabels.Queries.TryParseCategory(
                queryCategory, categoryType, category, out var parsedType, out var parsedCategory))
        {
            return await ShowActionFailureAsync(
                "query", caseId, caseRef, messageId, CaseWorkspaceLabels.Queries.CategoryRequired,
                null, null, details, cancellationToken, queryCategory);
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var trimmedDetails = string.IsNullOrWhiteSpace(details) ? null : details.Trim();
            await openCaseQuery.ExecuteAsync(
                new WhatsAppQueryOnMessage(actor, caseId, messageId, key, trimmedDetails, parsedType, parsedCategory),
                cancellationToken);
            StatusMessage = OperatorLabels.WhatsApp.QueryOpenedOn(caseRef);
        }
        catch (WhatsAppCaseLinkException ex)
        {
            return await ShowActionFailureAsync("query", caseId, caseRef, messageId,
                OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error), null, null, details, cancellationToken, queryCategory);
        }
        catch (InvalidOperationException ex) when (string.Equals(
            ex.Message, CaseQueryRules.ReportNotSentRefusal, StringComparison.Ordinal))
        {
            return await ShowActionFailureAsync("query", caseId, caseRef, messageId, ex.Message, null, null, details, cancellationToken, queryCategory);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnGetContactOptionsAsync(
        Guid? chatId,
        string? q,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor)
            || !StaffAuthorization.IsAuthorized(actor, StaffAccessRight.ManageOrganizationsAndPrincipals))
        {
            return Forbid();
        }

        var trimmed = q?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 100)
        {
            return new JsonResult(Array.Empty<object>());
        }

        var versions = chatId is { } cid && cid != Guid.Empty
            ? await decideContactLink.ReadLinkVersionsAsync(actor, cid, cancellationToken)
            : new Dictionary<Guid, long>();

        var principals = await contactDirectory.ListByRoleAsync(actor, ContactRole.Principal, cancellationToken);
        var claimSources = await contactDirectory.ListByRoleAsync(actor, ContactRole.ClaimSource, cancellationToken);
        var repairers = await contactDirectory.ListByRoleAsync(actor, ContactRole.Repairer, cancellationToken);

        var matches = principals
            .Concat(claimSources)
            .Concat(repairers)
            .Where(item => item.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || OperatorLabels.WhatsApp.ContactRoleLabel(item.Role.ToString()).Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .Select(item => new
            {
                id = item.OrganizationId,
                name = item.Name,
                role = OperatorLabels.WhatsApp.ContactRoleLabel(item.Role.ToString()),
                version = versions.TryGetValue(item.OrganizationId, out var ver) ? (long?)ver : null
            });

        return new JsonResult(matches);
    }

    public Task<IActionResult> OnPostConfirmContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? note,
        string? contactName,
        string? contactRole,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Confirm,
            expectedVersion,
            note,
            contactRole,
            operationKey,
            OperatorLabels.WhatsApp.ConfirmedContact(contactRole, contactName),
            cancellationToken);

    public Task<IActionResult> OnPostDismissContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Dismiss,
            expectedVersion,
            null,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactDismissed,
            cancellationToken);

    public Task<IActionResult> OnPostUnlinkContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Unlink,
            expectedVersion,
            null,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactUnlinked,
            cancellationToken);

    public Task<IActionResult> OnPostSetContactNoteAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? note,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.SetNote,
            expectedVersion,
            note ?? string.Empty,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactNoteSaved,
            cancellationToken);

    public async Task<IActionResult> OnPostSetFileCollectionAsync(
        Guid chatId,
        long expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!Request.HasFormContentType
            || !Request.Form.TryGetValue("collect", out var values)
            || values.Count != 1
            || values[0] is null)
        {
            return BadRequest();
        }

        var normalized = values[0]!.Trim().ToLowerInvariant();
        if (normalized is not ("" or "default" or "true" or "false"))
        {
            return BadRequest();
        }

        bool? parsed = normalized switch
        {
            "true" => true,
            "false" => false,
            "" or "default" => null,
            _ => null
        };

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await setFileIntake.ExecuteAsync(
                new WhatsAppChatFileIntakeChange(actor, chatId, parsed, expectedVersion, key),
                cancellationToken);
            StatusMessage = OperatorLabels.WhatsApp.FileCollectionSaved;
        }
        catch (WhatsAppLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.ContactLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        ChatId = chatId;
        return RedirectToCurrent();
    }

    private async Task<IActionResult> ExecuteContactLinkDecisionAsync(
        Guid chatId,
        Guid organizationId,
        WhatsAppLinkAction action,
        long? expectedVersion,
        string? note,
        string? contactRole,
        string? operationKey,
        string successNotice,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await decideContactLink.ExecuteAsync(
                new WhatsAppLinkDecision(actor, chatId, organizationId, action, expectedVersion, note, key),
                cancellationToken);
            StatusMessage = successNotice;
        }
        catch (WhatsAppLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.ContactLinkErrorText(ex.Error, contactRole);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        ChatId = chatId;
        return RedirectToCurrent();
    }

    /// <summary>
    /// Resolves a quoted reply's bare stanza id against stored provider ids
    /// (<c>{fromMe}_{chatJid}_{stanzaId}</c>, optionally followed by <c>_{authorJid}</c> in groups).
    /// </summary>
    public WhatsAppQuoteTarget? FindQuoteTarget(string? quotedStanzaId)
    {
        var stanza = quotedStanzaId?.Trim();
        if (string.IsNullOrEmpty(stanza) || SelectedThread is null)
        {
            return null;
        }

        var suffix = "_" + stanza;
        var middle = suffix + "_";
        var chatName = SelectedThread.Header.Chat.Name;

        foreach (var item in ChronologicalMessages)
        {
            var msg = item.Message;
            var providerId = msg.ProviderMessageId;
            if (string.IsNullOrEmpty(providerId))
            {
                continue;
            }

            if (string.Equals(providerId, stanza, StringComparison.Ordinal)
                || providerId.EndsWith(suffix, StringComparison.Ordinal)
                || providerId.Contains(middle, StringComparison.Ordinal))
            {
                var sender = OperatorLabels.WhatsApp.SenderDisplayName(
                    msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
                return new WhatsAppQuoteTarget(msg.MessageId, sender);
            }
        }

        return null;
    }

    /// <summary>
    /// Groups consecutive non-revoked image messages from the same sender within Core's
    /// burst gap (<see cref="WhatsAppBurstIntake.Gap"/>) on the same day with identical
    /// standing Case links into one album item so albums display as a grid and select as one.
    /// Breaks when a subsequent part carries its own text or quoted reply so no content is lost.
    /// </summary>
    private static List<WhatsAppThreadItem> BuildThreadItems(
        IReadOnlyList<WhatsAppThreadMessage> messages,
        string chatName)
    {
        var result = new List<WhatsAppThreadItem>(messages.Count);
        var i = 0;
        while (i < messages.Count)
        {
            var first = messages[i];
            if (IsAlbumCandidate(first.Message))
            {
                var group = new List<WhatsAppThreadMessage> { first };
                var firstSender = SenderKey(first.Message, chatName);
                var firstDay = OperatorLabels.OfficeDate(first.Message.TimestampUtc);
                var lastTime = first.Message.TimestampUtc;
                var j = i + 1;
                while (j < messages.Count && group.Count < 20)
                {
                    var next = messages[j];
                    if (!IsAlbumCandidate(next.Message))
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(next.Message.Body)
                        || !string.IsNullOrWhiteSpace(next.Message.Caption)
                        || !string.IsNullOrWhiteSpace(next.Message.QuotedBody)
                        || !string.IsNullOrWhiteSpace(next.Message.QuotedStanzaId))
                    {
                        break;
                    }

                    if (!SameStandingCases(first.Message.Cases, next.Message.Cases)
                        || !string.Equals(first.Message.Decision, next.Message.Decision, StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (!string.Equals(SenderKey(next.Message, chatName), firstSender, StringComparison.Ordinal)
                        || !string.Equals(OperatorLabels.OfficeDate(next.Message.TimestampUtc), firstDay, StringComparison.Ordinal)
                        || (next.Message.TimestampUtc - lastTime) > WhatsAppBurstIntake.Gap)
                    {
                        break;
                    }

                    group.Add(next);
                    lastTime = next.Message.TimestampUtc;
                    j++;
                }

                result.Add(new WhatsAppThreadItem(group));
                i = j;
            }
            else
            {
                result.Add(new WhatsAppThreadItem([first]));
                i++;
            }
        }

        return result;
    }

    private static bool IsAlbumCandidate(WhatsAppMessageRow msg) =>
        !msg.Revoked
        && (msg.HasFile || msg.HasThumbnail)
        && OperatorLabels.WhatsApp.IsImageMime(msg.MimeType, msg.MessageType)
        && !string.Equals(msg.MessageType, "sticker", StringComparison.OrdinalIgnoreCase);

    private static bool SameStandingCases(
        IReadOnlyList<WhatsAppCaseChip> left,
        IReadOnlyList<WhatsAppCaseChip> right)
    {
        if (left.Count == 0 && right.Count == 0)
        {
            return true;
        }

        var leftIds = left.Select(c => c.CaseId).ToHashSet();
        var rightIds = right.Select(c => c.CaseId).ToHashSet();
        return leftIds.SetEquals(rightIds);
    }

    private static List<WhatsAppThreadGroup> BuildThreadGroups(
        IReadOnlyList<WhatsAppThreadItem> items,
        string chatName)
    {
        var groups = new List<WhatsAppThreadGroup>();
        string? lastDay = null;
        string? currentRunKey = null;
        DateTimeOffset? currentRunLastUtc = null;
        List<WhatsAppThreadItem>? currentRunItems = null;
        var currentRunOutbound = false;
        var currentRunSender = string.Empty;
        var currentRunDay = string.Empty;
        var currentRunShowsDay = false;

        void FlushRun()
        {
            if (currentRunItems is { Count: > 0 })
            {
                groups.Add(new WhatsAppThreadGroup(
                    currentRunDay,
                    currentRunShowsDay,
                    IsSystemEvent: false,
                    currentRunOutbound,
                    currentRunSender,
                    currentRunItems));
                currentRunItems = null;
                currentRunKey = null;
                currentRunLastUtc = null;
            }
        }

        foreach (var item in items)
        {
            var msg = item.Primary.Message;
            var day = OperatorLabels.OfficeDate(msg.TimestampUtc);
            var isNewDay = !string.Equals(day, lastDay, StringComparison.Ordinal);
            if (isNewDay)
            {
                FlushRun();
                lastDay = day;
            }

            var isSystemEvent = !item.IsAlbum
                && !msg.Revoked
                && !msg.HasFile
                && !msg.HasThumbnail
                && string.IsNullOrWhiteSpace(msg.LocationText)
                && msg.Latitude is null
                && string.IsNullOrWhiteSpace(msg.PollName)
                && string.IsNullOrWhiteSpace(msg.EventName)
                && OperatorLabels.WhatsApp.IsSystemNoticeType(msg.MessageType);
            if (isSystemEvent)
            {
                FlushRun();
                groups.Add(new WhatsAppThreadGroup(
                    day,
                    isNewDay,
                    IsSystemEvent: true,
                    IsOutbound: false,
                    SenderName: string.Empty,
                    [item]));
                continue;
            }

            var isOutbound = msg.FromMe || msg.IsCollisionEngineersSender;
            var sender = OperatorLabels.WhatsApp.SenderDisplayName(
                msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
            var runKey = SenderKey(msg, chatName);
            var canAppend = currentRunItems is not null
                && !isNewDay
                && string.Equals(currentRunKey, runKey, StringComparison.Ordinal)
                && currentRunLastUtc is { } prevUtc
                && (msg.TimestampUtc - prevUtc) <= TimeSpan.FromMinutes(10);

            if (!canAppend)
            {
                FlushRun();
                currentRunKey = runKey;
                currentRunOutbound = isOutbound;
                currentRunSender = sender;
                currentRunDay = day;
                currentRunShowsDay = isNewDay;
                currentRunItems = [item];
            }
            else
            {
                currentRunItems!.Add(item);
            }

            currentRunLastUtc = item.Messages[^1].Message.TimestampUtc;
        }

        FlushRun();
        return groups;
    }

    private static string SenderKey(WhatsAppMessageRow msg, string chatName)
    {
        if (msg.FromMe)
        {
            return "me";
        }

        var side = msg.IsCollisionEngineersSender ? "ce" : "in";
        if (!string.IsNullOrWhiteSpace(msg.SenderPhone))
        {
            return $"{side}:phone:{msg.SenderPhone.Trim()}";
        }

        var name = OperatorLabels.WhatsApp.SenderDisplayName(
            msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
        return $"{side}:name:{name}";
    }

    private async Task<IActionResult> RespondWithNoticeAsync(
        bool isError,
        bool isWarning,
        string noticeText,
        Guid? retryCaseId,
        List<Guid> retryIds,
        CancellationToken cancellationToken)
    {
        var serializedRetry = retryCaseId is not null && retryIds.Count > 0
            ? string.Join(",", retryIds.Select(id => id.ToString("N")))
            : null;
        var totalBytes = Encoding.UTF8.GetByteCount(noticeText)
            + (serializedRetry is null ? 0 : Encoding.UTF8.GetByteCount(serializedRetry));
        if (totalBytes > MaximumCookieNoticeBytes)
        {
            WarningMessage = null;
            ErrorMessage = null;
            RetryFileCaseId = null;
            RetryFileMessageIds = null;
            _inPlaceWarningMessage = isWarning ? noticeText : null;
            _inPlaceErrorMessage = isError ? noticeText : null;
            _inPlaceRetryFileCaseId = retryCaseId;
            _inPlaceRetryFileMessageIds = retryIds;
            return await OnGetAsync(cancellationToken);
        }

        if (isError)
        {
            ErrorMessage = noticeText;
        }
        else if (isWarning)
        {
            WarningMessage = noticeText;
        }

        if (serializedRetry is not null)
        {
            RetryFileCaseId = retryCaseId;
            RetryFileMessageIds = serializedRetry;
        }

        return RedirectToCurrent();
    }

    private async Task<string> DescribeCaseLeaseConflictAsync(
        Guid caseId,
        string caseReference,
        ActionActor actor,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is CaseEditLeaseConflictException)
        {
            var frame = await getCasePageFrame.ExecuteAsync(new GetCaseSectionQuery(caseId, actor), cancellationToken);
            if (frame?.ActiveEditLease is { } activeLease)
            {
                var isSelf = CaseEditAuthority.IsHolder(activeLease.HolderKind, activeLease.Holder, actor);
                if (isSelf)
                {
                    return EditModeDisplay.CaseHeldBy(CaseEditAuthorityHolder.Unnamed, isSelf: true);
                }

                var holder = await describeEditAuthorityHolder.ExecuteAsync(
                    activeLease.HolderKind,
                    activeLease.Holder,
                    actor,
                    cancellationToken);
                var editorName = holder.IsAutomation
                    ? CaseEditAuthorityHolder.AutomationName
                    : string.IsNullOrWhiteSpace(holder.DisplayName)
                        ? "another member of staff"
                        : holder.DisplayName;
                return OperatorLabels.CaseCurrentlyBeingEdited(caseReference, editorName);
            }

            return OperatorLabels.CaseCurrentlyBeingEdited(caseReference, "another member of staff");
        }

        return Pegasus.Web.Pages.Cases.CaseMutationPageModel.ClaimLeaseFailureMessage(exception);
    }

    private static bool IsKnownManualChaseRefusal(string message) =>
        string.Equals(message, RecordManualCaseChase.NotReadyRefusal, StringComparison.Ordinal)
        || string.Equals(message, RecordManualCaseChase.NoDueWorkRefusal, StringComparison.Ordinal)
        || string.Equals(message, RecordManualCaseChase.NotScheduledRefusal, StringComparison.Ordinal);

    private static List<Guid> ParseRetryIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var result = new List<Guid>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id) && id != Guid.Empty)
            {
                result.Add(id);
            }
        }

        return result;
    }

    private async Task<IReadOnlyDictionary<Guid, CaseWorkflowRecord?>> LoadLinkedCaseWorkflowsAsync(
        IReadOnlyList<WhatsAppThreadMessage> messages,
        CancellationToken cancellationToken)
    {
        var distinctCaseIds = messages
            .SelectMany(item => item.Message.Cases)
            .Select(chip => chip.CaseId)
            .Distinct()
            .ToList();
        var found = await caseWorkflows.GetManyAsync(distinctCaseIds, cancellationToken);
        return found.ToDictionary(item => item.Key, item => (CaseWorkflowRecord?)item.Value);
    }

    public string? SerializeFileMeta(
        WhatsAppThreadItem item,
        bool hasConfirmedContact,
        bool? autoIngestOverride)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Primary.Message.Revoked)
        {
            return null;
        }

        var cases = item.Messages
            .SelectMany(x => x.Message.Cases)
            .GroupBy(c => c.CaseId)
            .Select(g => g.First())
            .Select(c => new
            {
                id = c.CaseId.ToString("D"),
                @ref = c.CaseReference,
                label = OperatorLabels.WhatsApp.FileCaseOptionLabel(
                    c.CaseReference,
                    LinkedCaseWorkflows.GetValueOrDefault(c.CaseId))
            })
            .ToList();
        if (cases.Count == 0)
        {
            return null;
        }

        var files = new List<object>();
        foreach (var entry in item.Messages)
        {
            var pm = entry.Message;
            if (pm.Revoked
                || string.Equals(pm.MessageType, "sticker", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hasMedia = pm.FileKept || pm.HasFile || !string.IsNullOrWhiteSpace(pm.FileName);
            if (!hasMedia)
            {
                continue;
            }

            var name = string.IsNullOrWhiteSpace(pm.FileName) ? OperatorLabels.WhatsApp.UnnamedFile : pm.FileName.Trim();
            var linkedCaseIds = pm.Cases.Select(c => c.CaseId.ToString("D")).Distinct().ToArray();
            if (pm.FileKept && !string.IsNullOrWhiteSpace(pm.MimeType))
            {
                var filedCaseIds = pm.Cases
                    .Where(c => c.IsFiledOnCase)
                    .Select(c => c.CaseId.ToString("D"))
                    .Distinct()
                    .ToArray();
                files.Add(new
                {
                    id = pm.MessageId.ToString("D"),
                    name,
                    kept = true,
                    cases = linkedCaseIds,
                    filedCases = filedCaseIds,
                    unreadyReason = (string?)null
                });
            }
            else
            {
                var unreadyReason = UnreadyMediaLabel(pm, hasConfirmedContact, autoIngestOverride);
                files.Add(new
                {
                    id = pm.MessageId.ToString("D"),
                    name,
                    kept = false,
                    cases = linkedCaseIds,
                    filedCases = Array.Empty<string>(),
                    unreadyReason
                });
            }
        }

        if (files.Count == 0)
        {
            return null;
        }

        return JsonSerializer.Serialize(new { cases, files });
    }

    public bool CanRecordChase(Guid caseId) =>
        LinkedCaseWorkflows.GetValueOrDefault(caseId) is { Archive: null, State: CaseLifecycleState.NotReady, DueWork.State: CaseDueWorkState.Scheduled };

    public bool CanOpenQuery(Guid caseId) =>
        LinkedCaseWorkflows.GetValueOrDefault(caseId) is { } workflow && CaseQueryRules.CanOpen(workflow);

    public string SerializeChaseCaseTargets(IEnumerable<WhatsAppCaseChip> chips) =>
        JsonSerializer.Serialize(
            chips
                .GroupBy(c => c.CaseId)
                .Select(g => g.First())
                .Select(c => new
                {
                    id = c.CaseId.ToString("D"),
                    @ref = c.CaseReference,
                    label = OperatorLabels.WhatsApp.ChaseCaseOptionLabel(
                        c.CaseReference,
                        LinkedCaseWorkflows.GetValueOrDefault(c.CaseId))
                }));

    public string SerializeQueryCaseTargets(IEnumerable<WhatsAppCaseChip> chips) =>
        JsonSerializer.Serialize(
            chips
                .GroupBy(c => c.CaseId)
                .Select(g => g.First())
                .Select(c => new
                {
                    id = c.CaseId.ToString("D"),
                    @ref = c.CaseReference,
                    label = OperatorLabels.WhatsApp.QueryCaseOptionLabel(
                        c.CaseReference,
                        LinkedCaseWorkflows.GetValueOrDefault(c.CaseId))
                }));

    public static string MessageSnippet(WhatsAppMessageRow message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var trimmed = OperatorLabels.WhatsApp.MessageText(
            message.Revoked, message.Body, message.Caption, message.FileName, message.MessageType);
        return trimmed.Length > 140 ? trimmed[..137] + "…" : trimmed;
    }

    private static string UnreadyMediaLabel(
        WhatsAppMessageRow pm,
        bool hasConfirmedContact,
        bool? autoIngestOverride)
    {
        if (OperatorLabels.WhatsApp.IsVideoType(pm.MimeType, pm.MessageType))
        {
            return OperatorLabels.WhatsApp.NotCollectedVideo;
        }

        if (string.Equals(pm.MessageType, "audio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pm.MessageType, "ptt", StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(pm.MimeType)
                && pm.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)))
        {
            return OperatorLabels.WhatsApp.AudioNotCollected;
        }

        return OperatorLabels.WhatsApp.UncachedMediaLabel(
            isVideo: false,
            pm.LinkAsksForFile,
            pm.CachedOnOfficePc,
            hasConfirmedContact,
            autoIngestOverride);
    }

    private RedirectToPageResult RedirectToCurrent() =>
        RedirectToPage("/WhatsApp/Index", new
        {
            scope = Scope,
            contact = Contact,
            category = Category,
            search = Search,
            chatId = ChatId,
            chatSkip = ChatSkip > 0 ? ChatSkip : (int?)null,
            beforeUtc = BeforeUtc?.ToString("O"),
            beforeId = BeforeId
        });
}

/// <summary>An in-thread parent message that a quoted reply can jump to.</summary>
public sealed record WhatsAppQuoteTarget(Guid MessageId, string SenderName);

/// <summary>One rendered item in a chat thread: a single message or a multi-image album.</summary>
public sealed record WhatsAppThreadItem(IReadOnlyList<WhatsAppThreadMessage> Messages)
{
    public WhatsAppThreadMessage Primary => Messages[0];
    public bool IsAlbum => Messages.Count > 1;
}

/// <summary>A day-scoped system event or consecutive sender run in the chat thread.</summary>
public sealed record WhatsAppThreadGroup(
    string Day,
    bool ShowDayDivider,
    bool IsSystemEvent,
    bool IsOutbound,
    string SenderName,
    IReadOnlyList<WhatsAppThreadItem> Items);
