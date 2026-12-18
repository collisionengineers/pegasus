using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

public sealed record CaseWhatsAppContactOption(Guid OrganizationId, string Name, string Label);

public sealed record CaseWhatsAppTabView(
    Guid CaseId,
    string CaseReference,
    string? Registration,
    DateTimeOffset? ReceivedAtUtc,
    bool IsArchived,
    bool IsClosed,
    bool IsHeld,
    bool IsTriage,
    long CaseVersion,
    string? EditLeaseToken,
    bool CanEditCase,
    bool CanFileReadyMedia,
    bool CanRecordChase,
    bool CanOpenQuery,
    string Mode,
    int LinkedCount,
    IReadOnlyList<WhatsAppMessageRow> LinkedMessages,
    IReadOnlyList<CaseWhatsAppContactOption> ContactOptions,
    Guid? SelectedOrganizationId,
    string? SelectedContactName,
    string ContactFilter,
    string? SearchText,
    IReadOnlyList<WhatsAppMessageRow> ContactMessages,
    bool HasEarlierMessages,
    bool IsViewingEarlierPage,
    DateTimeOffset? OldestMessageUtc,
    Guid? OldestMessageId,
    IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>> Receipts,
    IReadOnlyDictionary<Guid, IReadOnlyList<WhatsAppContactChip>> ChatContacts,
    string? ReaderStateText,
    string? ReaderNoticeTone);

/// <summary>
/// The Case <c>Files → WhatsApp · N</c> tab (v56 Stage 2, PR P6a).
/// On Case GET only one COUNT query runs (and only when WhatsApp is configured);
/// linked messages and the <c>All from contact</c> feed load lazily here.
/// </summary>
public sealed partial class DetailsModel
{
    public const int DefaultCaseWhatsAppTake = 50;

    /// <summary>
    /// Cookie TempData ceiling for a WhatsApp outcome notice before rendering the Case page
    /// in-request via <see cref="CaseMutationPageModel.AnswerInPlace"/> so large multi-file
    /// lists never enlarge cookies or trip request-header limits on redirect.
    /// </summary>
    private const int MaximumCookieNoticeBytes = 1500;

    public bool WhatsAppConfigured =>
        whatsAppBridge?.IsConfigured == true && readCaseWhatsApp is not null;

    public int WhatsAppLinkedCount { get; private set; }

    public async Task<IActionResult> OnGetWhatsAppTabAsync(
        Guid id,
        string? mode = "linked",
        Guid? organizationId = null,
        string? filter = "all",
        string? search = null,
        DateTimeOffset? beforeUtc = null,
        Guid? beforeId = null,
        [FromHeader(Name = "X-Pegasus-Edit-Lease")] string? renderLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var frame = await getCasePageFrame.ExecuteAsync(new(id, actor), cancellationToken);
        string caseReference;
        string? registration;
        DateTimeOffset? receivedAtUtc;
        bool isArchived;
        bool isClosed;
        bool isHeld;
        bool isTriage;
        long caseVersion;
        string? activeLeaseToken = null;
        bool canRecordChase = false;
        bool canOpenQuery = false;

        if (frame is not null)
        {
            caseReference = frame.Workflow.Identity.Reference;
            registration = frame.Summary.Registration;
            // A contact's messages start from when the Case was in fact
            // received; a changed Received date is for display and the report.
            receivedAtUtc = frame.Summary.ReceivedBeforeChangeAtUtc ?? frame.Summary.ReceivedAtUtc;
            isArchived = frame.Workflow.Archive is not null;
            isClosed = CaseLifecycleRules.IsTerminal(frame.Workflow.State);
            isHeld = frame.Workflow.State == CaseLifecycleState.Held;
            isTriage = false;
            caseVersion = frame.Workflow.Version;

            if (!isArchived
                && !isClosed
                && !string.IsNullOrWhiteSpace(renderLeaseToken)
                && validateCaseRenderLease is not null
                && await validateCaseRenderLease.ExecuteAsync(
                    new(id, actor, renderLeaseToken), cancellationToken))
            {
                activeLeaseToken = renderLeaseToken;
            }

            canRecordChase = activeLeaseToken is not null
                && frame.Workflow.State == CaseLifecycleState.NotReady
                && frame.Workflow.DueWork is { State: CaseDueWorkState.Scheduled };
            canOpenQuery = CaseQueryRules.CanOpen(frame.Workflow);
        }
        else
        {
            var triagePorts = HttpContext.RequestServices.GetService<TriageCasePorts>();
            var triage = triagePorts is null
                ? null
                : await triagePorts.GetTriage.ExecuteAsync(new(id, actor), cancellationToken);
            if (triage is null)
            {
                return NotFound();
            }

            caseReference = triage.Record.Reference;
            registration = triage.Record.NormalizedVehicleRegistration;
            receivedAtUtc = null;
            isArchived = false;
            isClosed = false;
            isHeld = false;
            isTriage = true;
            caseVersion = 0;
        }

        var activeMode = string.Equals(mode, "contact", StringComparison.OrdinalIgnoreCase)
            ? "contact"
            : "linked";
        var normalizedFilter = filter is "vrm" or "not-on-case" or "vrm-not-on-case" ? filter : "all";

        IReadOnlyList<WhatsAppMessageRow> linkedMessages = [];
        IReadOnlyList<WhatsAppMessageRow> contactMessages = [];
        var contactOptions = new List<CaseWhatsAppContactOption>();
        Guid? selectedOrg = null;
        string? selectedContactName = null;
        var linkedCount = 0;
        var hasEarlier = false;
        var isEarlierPage = beforeUtc is not null && beforeId is not null;
        DateTimeOffset? oldestUtc = null;
        Guid? oldestId = null;
        WhatsAppPageDetails details = new(
            new Dictionary<Guid, IReadOnlyList<WhatsAppReceiptRow>>(),
            new Dictionary<Guid, IReadOnlyList<WhatsAppContactChip>>());

        try
        {
            linkedCount = await readCaseWhatsApp!.CountAsync(actor, id, cancellationToken);
            var caseContacts = await readCaseWhatsApp.ContactsAsync(actor, id, cancellationToken);
            foreach (var contact in caseContacts)
            {
                var roleLabel = OperatorLabels.WhatsApp.ContactRoleLabel(contact.Role);
                var label = string.IsNullOrWhiteSpace(roleLabel)
                    ? contact.Name
                    : $"{contact.Name} · {roleLabel}";
                contactOptions.Add(new(contact.OrganizationId, contact.Name, label));
            }

            var selected = organizationId is { } requested
                ? contactOptions.FirstOrDefault(item => item.OrganizationId == requested)
                : null;
            selected ??= contactOptions.Count > 0 ? contactOptions[0] : null;
            selectedOrg = selected?.OrganizationId;
            selectedContactName = selected?.Name;

            var page = new WhatsAppPage(beforeUtc, beforeId, DefaultCaseWhatsAppTake + 1);

            if (activeMode == "linked")
            {
                var raw = await readCaseWhatsApp.LinkedAsync(actor, id, page, cancellationToken);
                hasEarlier = raw.Count > DefaultCaseWhatsAppTake;
                var slice = hasEarlier ? raw.Take(DefaultCaseWhatsAppTake).ToList() : raw;
                if (slice.Count > 0)
                {
                    oldestUtc = slice[^1].TimestampUtc;
                    oldestId = slice[^1].MessageId;
                }

                linkedMessages = [.. slice.Reverse()];
            }
            else if (selectedOrg is { } orgId)
            {
                var vrm = string.IsNullOrWhiteSpace(registration) ? null : registration.Trim();
                var textQuery = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
                var registrationFilter = normalizedFilter is "vrm" or "vrm-not-on-case" ? vrm : null;
                Guid? notOnCaseId = normalizedFilter is "not-on-case" or "vrm-not-on-case" ? id : null;
                var feedFilter = new WhatsAppContactFeedFilter(receivedAtUtc, textQuery, notOnCaseId, registrationFilter);
                var raw = await readCaseWhatsApp.FromContactAsync(actor, orgId, feedFilter, page, cancellationToken);
                hasEarlier = raw.Count > DefaultCaseWhatsAppTake;
                var slice = hasEarlier ? raw.Take(DefaultCaseWhatsAppTake).ToList() : raw;
                if (slice.Count > 0)
                {
                    oldestUtc = slice[^1].TimestampUtc;
                    oldestId = slice[^1].MessageId;
                }

                contactMessages = [.. slice.Reverse()];
            }

            // One read of two statements for whatever the tab shows beside its messages.
            details = await readCaseWhatsApp.DetailsAsync(
                actor, activeMode == "linked" ? linkedMessages : contactMessages, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        // One current reader is current (the lead's ruling of 8 December 2026);
        // the tab shows the reader's state, as a notice, only when none is.
        var nowUtc = clock.GetUtcNow();
        IReadOnlyList<WhatsAppBridgeState> recorded = bridgeStates is null ? [] : await bridgeStates.ListAsync(cancellationToken);
        IReadOnlyList<string> configuredReaderIds = whatsAppBridge is null ? [] : whatsAppBridge.Directory.ReaderIds;
        var readers = WhatsAppBridgeHealthPolicy.ResolveReaders(configuredReaderIds, recorded, nowUtc);
        var primary = WhatsAppBridgeHealthPolicy.SelectPrimaryForStaff(readers);
        var readerHealth = primary?.Assessment.State ?? ServiceHealthState.Configured;
        var readerIsCurrent = readerHealth == ServiceHealthState.Current;

        var view = new CaseWhatsAppTabView(
            id,
            caseReference,
            registration,
            receivedAtUtc,
            isArchived,
            isClosed,
            isHeld,
            isTriage,
            caseVersion,
            activeLeaseToken,
            CanEditCase: !isTriage && !isArchived && !isClosed && activeLeaseToken is not null,
            CanFileReadyMedia: !isTriage && LinkWhatsAppMessagesAndFileReadyMedia.CanFileToCase(frame?.Workflow) && activeLeaseToken is not null,
            CanRecordChase: canRecordChase,
            CanOpenQuery: canOpenQuery,
            activeMode,
            linkedCount,
            linkedMessages,
            contactOptions,
            selectedOrg,
            selectedContactName,
            normalizedFilter,
            search,
            contactMessages,
            hasEarlier,
            isEarlierPage,
            oldestUtc,
            oldestId,
            details.Receipts,
            details.ChatContacts,
            readerIsCurrent ? null : OperatorLabels.WhatsApp.HealthSummary(primary?.State, nowUtc),
            readerIsCurrent ? null : OperatorLabels.WhatsApp.HealthNotice(readerHealth));

        return Partial("Cases/Shared/_CaseWhatsApp", view);
    }

    public async Task<IActionResult> OnPostLinkWhatsAppAsync(
        Guid id,
        Guid[]? messageIds,
        string? caseReference,
        string? reason,
        string? operationKey,
        bool fileReadyMedia = false,
        long? expectedVersion = null,
        string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured || linkWhatsAppMessagesToCase is null)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var isTriage = await getCaseKind.ExecuteAsync(id, cancellationToken) == CaseType.Triage;
        var ids = (messageIds ?? []).Where(mid => mid != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
            return RedirectToCaseWhatsApp(id, isTriage);
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var linkedNotice = string.IsNullOrWhiteSpace(caseReference)
                ? OperatorLabels.WhatsApp.LinkedToThisCase
                : OperatorLabels.WhatsApp.LinkedTo(caseReference);

            // With the choice ticked the selection is linked and each held file is filed once
            // under the edit lease; the notice uses the sentences the tab already has.
            if (fileReadyMedia && !isTriage && linkAndFileReadyMedia is not null)
            {
                var workflow = await caseWorkflows.GetAsync(id, cancellationToken);
                var cannotFileToCase = !LinkWhatsAppMessagesAndFileReadyMedia.CanFileToCase(workflow);
                if (cannotFileToCase || expectedVersion is not { } version || string.IsNullOrWhiteSpace(editLeaseToken))
                {
                    // No edit session, or a closed/Held Case (v63 letters C and K): the selection is still linked, and nothing is filed.
                    await linkWhatsAppMessagesToCase.ExecuteAsync(
                        new WhatsAppManualCaseLink(actor, id, ids, reason, key),
                        cancellationToken);
                    SetWhatsAppNotice(isTriage, isError: false, linkedNotice);
                    TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.EditLeaseRequiredNotice;
                    return RedirectToCaseWhatsApp(id, isTriage);
                }

                var result = await linkAndFileReadyMedia.ExecuteAsync(
                    new WhatsAppLinkAndFileRequest(actor, id, ids, reason, key, version, editLeaseToken),
                    cancellationToken);
                var (noticeText, isWarning) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(result);
                if (result.Stop != WhatsAppFilingStop.None)
                {
                    // The edit session ended before every file's turn; the rest stay linked, unfiled,
                    // and the page leaves edit mode rather than reclaiming a lost session.
                    ClearLeaseState();
                }
                else if (result.Files.Any(file => file.State == WhatsAppReadyFileState.Filed))
                {
                    // A member of staff's write ended the lease: claim it again so the Case stays in edit mode,
                    // by the steps every Case command takes that keeps the session.
                    ClearLeaseState();
                    await ReclaimLeaseAsync(id, CancellationToken.None);
                }

                if (System.Text.Encoding.UTF8.GetByteCount(noticeText) > MaximumCookieNoticeBytes)
                {
                    // Keep every requested filename without bloating cookie TempData or request headers on redirect.
                    AnswerInPlace();
                    Say(isWarning ? WarningTempDataKey : StatusTempDataKey, noticeText);
                    if (result.Stop != WhatsAppFilingStop.None)
                    {
                        Say(ErrorTempDataKey, OperatorLabels.WhatsApp.EditLeaseRequiredNotice);
                    }

                    SectionFilter = "files";
                    return await OnGetAsync(id, null, null, cancellationToken);
                }

                if (isWarning)
                {
                    TempData[WarningTempDataKey] = noticeText;
                }
                else
                {
                    SetWhatsAppNotice(isTriage, isError: false, noticeText);
                }

                if (result.Stop != WhatsAppFilingStop.None)
                {
                    TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.EditLeaseRequiredNotice;
                }

                return RedirectToCaseWhatsApp(id, isTriage);
            }

            await linkWhatsAppMessagesToCase.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, id, ids, reason, key),
                cancellationToken);
            SetWhatsAppNotice(isTriage, isError: false, linkedNotice);
        }
        catch (WhatsAppCaseLinkException ex)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error));
        }
        catch (ArgumentException)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id, isTriage);
    }

    public async Task<IActionResult> OnPostUnlinkWhatsAppAsync(
        Guid id,
        Guid messageId,
        string? caseReference,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured || unlinkWhatsAppMessageFromCase is null)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var isTriage = await getCaseKind.ExecuteAsync(id, cancellationToken) == CaseType.Triage;
        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await unlinkWhatsAppMessageFromCase.ExecuteAsync(
                new WhatsAppManualCaseUnlink(actor, id, messageId, reason, key),
                cancellationToken);
            SetWhatsAppNotice(
                isTriage,
                isError: false,
                string.IsNullOrWhiteSpace(caseReference)
                    ? OperatorLabels.WhatsApp.UnlinkedFromThisCase
                    : OperatorLabels.WhatsApp.UnlinkedFrom(caseReference) + ".");
        }
        catch (WhatsAppCaseLinkException ex)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error));
        }
        catch (ArgumentException)
        {
            SetWhatsAppNotice(isTriage, isError: true, OperatorLabels.ActionNotApplied);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id, isTriage);
    }

    public Task<IActionResult> OnPostFileWhatsAppMediaAsync(
        Guid id,
        Guid messageId,
        WhatsAppFileTarget target,
        long expectedVersion,
        string? editLeaseToken,
        string? operationKey,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        if (string.IsNullOrWhiteSpace(editLeaseToken))
        {
            TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.EditLeaseRequiredNotice;
            return Task.FromResult<IActionResult>(RedirectToCaseWhatsApp(id, isTriage: false));
        }

        var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
        var successNotice = target == WhatsAppFileTarget.Image
            ? OperatorLabels.WhatsApp.FiledToCaseImages
            : OperatorLabels.WhatsApp.FiledToCaseDocuments;
        return ExecuteCommandAsync(
            id,
            editLeaseToken,
            "file_whatsapp_media",
            async actor =>
            {
                var result = await fileWhatsAppMediaToCase.ExecuteAsync(
                    new WhatsAppFileToCase(actor, id, messageId, target, key, expectedVersion, editLeaseToken),
                    cancellationToken);
                if (result.DocumentOccurrenceId is null)
                {
                    ContinueSession(editLeaseToken);
                    return null;
                }
                return successNotice;
            },
            ex => ex is WhatsAppCaseLinkException wa ? OperatorLabels.WhatsApp.CaseLinkErrorText(wa.Error) : CaseCommandRefused,
            caseId => RedirectToCaseWhatsApp(caseId, isTriage: false),
            keepEditing: true);
    }

    public Task<IActionResult> OnPostRecordWhatsAppChaseAsync(
        Guid id,
        Guid messageId,
        long expectedVersion,
        string? editLeaseToken,
        string? targetParty,
        string? outcome,
        string? note,
        string? operationKey,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured)
        {
            return Task.FromResult<IActionResult>(NotFound());
        }

        if (string.IsNullOrWhiteSpace(editLeaseToken))
        {
            TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.EditLeaseRequiredNotice;
            return Task.FromResult<IActionResult>(RedirectToCaseWhatsApp(id, isTriage: false));
        }

        if (string.IsNullOrWhiteSpace(targetParty) || string.IsNullOrWhiteSpace(outcome))
        {
            TempData[ErrorTempDataKey] = OperatorLabels.ActionNotApplied;
            return Task.FromResult<IActionResult>(RedirectToCaseWhatsApp(id, isTriage: false));
        }

        var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
        var trimmedTarget = targetParty.Trim();
        var trimmedOutcome = outcome.Trim();
        var trimmedNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        return ExecuteCaseCommandAsync(
            id,
            editLeaseToken,
            "record_whatsapp_chase",
            actor => recordWhatsAppCaseChase.ExecuteAsync(
                new(
                    messageId,
                    new ManualChaseRecord(
                        id,
                        expectedVersion,
                        editLeaseToken,
                        actor,
                        key,
                        RecordWhatsAppCaseChase.Channel,
                        trimmedTarget,
                        clock.GetUtcNow(),
                        trimmedOutcome,
                        trimmedNote)),
                cancellationToken),
            OperatorLabels.WhatsApp.ChaseRecordedNotice,
            caseId => RedirectToCaseWhatsApp(caseId, isTriage: false),
            keepEditing: true,
            refusal: ex => ex is WhatsAppCaseLinkException wa ? OperatorLabels.WhatsApp.CaseLinkErrorText(wa.Error) : null);
    }

    public async Task<IActionResult> OnPostOpenWhatsAppQueryAsync(
        Guid id,
        Guid messageId,
        string? details,
        string? operationKey,
        string? queryCategory = null,
        string? categoryType = null,
        string? category = null,
        CancellationToken cancellationToken = default)
    {
        if (!WhatsAppConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!CaseWorkspaceLabels.Queries.TryParseCategory(
                queryCategory, categoryType, category, out var parsedType, out var parsedCategory))
        {
            TempData[ErrorTempDataKey] = CaseWorkspaceLabels.Queries.CategoryRequired;
            return RedirectToCaseWhatsApp(id, isTriage: false);
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await openWhatsAppCaseQuery.ExecuteAsync(
                new WhatsAppQueryOnMessage(
                    actor,
                    id,
                    messageId,
                    key,
                    string.IsNullOrWhiteSpace(details) ? null : details.Trim(),
                    parsedType,
                    parsedCategory),
                cancellationToken);
            TempData[StatusTempDataKey] = OperatorLabels.WhatsApp.QueryOpenedNotice;
        }
        catch (WhatsAppCaseLinkException ex)
        {
            TempData[ErrorTempDataKey] = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            TempData[ErrorTempDataKey] = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCaseWhatsApp(id, isTriage: false);
    }

    private void SetWhatsAppNotice(bool isTriage, bool isError, string text)
    {
        if (isTriage)
        {
            TempData["TriageStatus"] = text;
            return;
        }

        TempData[isError ? ErrorTempDataKey : StatusTempDataKey] = text;
    }

    private RedirectToPageResult RedirectToCaseWhatsApp(Guid id, bool isTriage) =>
        isTriage
            ? RedirectToPage("/Cases/Details", null, new { id }, "triage-files-whatsapp")
            : RedirectToPage("/Cases/Details", null, new { id, section = "files", view = ReturnView }, "case-files-whatsapp");
}
