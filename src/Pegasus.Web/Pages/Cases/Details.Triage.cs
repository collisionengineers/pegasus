using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Operations;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;
using Labels = Pegasus.Web.Presentation.OperatorLabels.Triage;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// What a Triage Case's record renders on <c>/Cases/{id}</c> (v31 C, Contact
/// sheet): the ribbon with its Actions menu, the finding, and the Images,
/// Files (Documents and Correspondence) and Notes tabs, with the Record
/// finding dialog and the reply composer. It opens read only; Edit holds the
/// Triage edit scope for the changes (<see cref="RecordEditSession"/>), as
/// Edit on any other Case holds its lease.
/// </summary>
public sealed class TriageCaseView(TriageDetail triage)
{
    public TriageDetail Triage { get; } = triage ?? throw new ArgumentNullException(nameof(triage));

    public TriageRecord Record => Triage.Record;

    /// <summary>The Triage Case's <c>t.</c> Case/PO.</summary>
    public string Reference => Triage.Record.Reference;

    public IReadOnlyList<TriageFinding> ActiveFindings { get; set; } = [];

    /// <summary>The finding the record stands on, when it has exactly one.</summary>
    public TriageFinding? CurrentFinding => ActiveFindings.Count == 1 ? ActiveFindings[0] : null;

    public RetainedMailDetail? RetainedMail { get; set; }

    /// <summary>The request e-mail's conversation, shown beside the reply; empty when no composer is offered.</summary>
    public IReadOnlyList<MailConversationRow> ReplyConversation { get; set; } = [];

    public StaffMailOperation? ReplyOperation { get; set; }

    public bool ReplyOperationBlocked { get; set; }

    /// <summary>
    /// The outcome reply for this completion has been sent; only Reopen and a
    /// fresh completion offer Reply with finding again.
    /// </summary>
    public bool OutcomeReplySent => TriageLifecycleRules.OutcomeReplySent(Triage);

    /// <summary>Which mailboxes the reply may leave from, and the default (<see cref="StaffMailAnswer"/>).</summary>
    public StaffMailAnswer ReplyAnswer { get; set; } = StaffMailAnswer.None;

    /// <summary>The From staff chose in a refused send, chosen again on its redisplay.</summary>
    public Guid? ReplyFromMailboxId { get; set; }

    public string ReplyOperationKey { get; set; } = string.Empty;

    public string? ReplyTo { get; set; }

    public string? ReplyCc { get; set; }

    public string? ReplySubject { get; set; }

    public string? ReplyBody { get; set; }

    /// <summary>The reply this state offers: the chaser, Reply with finding, or none once Cancelled.</summary>
    public StaffMailPurpose? ReplyPurpose => TriageLifecycleRules.ReplyPurpose(Record.State);

    public bool IsOutcomeReply => ReplyPurpose == StaffMailPurpose.TriageOutcomeReply;

    /// <summary>A reply can be sent: the Triage came by e-mail and a mailbox may answer it.</summary>
    public bool CanSendReply => RetainedMail is not null && ReplyAnswer.CanSend;

    /// <summary>
    /// Reply with finding is offered: the Triage is Completed, a reply can be
    /// sent, no send is in flight and the outcome reply has not been sent.
    /// </summary>
    public bool OffersReply => IsOutcomeReply && OffersComposer;

    /// <summary>
    /// The composer is offered: the state has a reply, a reply can be sent, no
    /// send is in flight and the outcome reply has not been sent.
    /// </summary>
    public bool OffersComposer =>
        ReplyPurpose is not null && CanSendReply && !ReplyOperationBlocked && !OutcomeReplySent;

    /// <summary>The completion notice carries a Reply with finding link when a reply can be sent.</summary>
    public bool NoticeOffersReply { get; set; }

    /// <summary>
    /// The composer opens as the page loads: Record finding was saved with
    /// Reply with finding ticked, or a send was refused and its draft is shown
    /// again with the reasons.
    /// </summary>
    public bool ComposerOpensOnLoad { get; set; }

    /// <summary>A refused send's reasons belong to the composer, not the page.</summary>
    public bool ReplyRefused { get; set; }

    /// <summary>The refused send's reasons show in the composer when it is offered, otherwise on the page.</summary>
    public bool ReasonsInComposer => ReplyRefused && OffersComposer;

    public IReadOnlyList<StaffMailAttachmentOption> AvailableAttachments { get; set; } = [];

    public IReadOnlyList<string> SelectedAttachments { get; set; } = [];

    /// <summary>
    /// The photographs the Principal attached to the Triage request: the origin
    /// receipt's own retained assets. A Triage Case staff created directly has
    /// no origin receipt, so none.
    /// </summary>
    public IReadOnlyList<IntakeAssetRecord> EvidenceImages { get; set; } = [];

    /// <summary>
    /// What the link to the origin receipt opens, named for the material
    /// itself: an e-mail for mailbox material, a file otherwise.
    /// </summary>
    public bool SourceIsEmail { get; set; }

    /// <summary>Open file: the retained original through the kept source route; none without an origin receipt.</summary>
    public string? OpenFileHref => Record.Origin is { } origin
        ? $"/Received/{origin.ReceiptId:D}/Source"
        : null;

    public string? AssigneeName { get; set; }

    /// <summary>
    /// The record's edit controls; null while it takes no change (Cancelled,
    /// or Completed with no one finding to correct).
    /// </summary>
    public RecordEditState? Editing { get; set; }

    public bool IsEditing => Editing?.IsEditing == true;

    /// <summary>The token every save the page draws presents.</summary>
    public string EditLeaseToken => Editing?.Token ?? string.Empty;

    /// <summary>The linked instruction Case's Case/PO, when it can be read.</summary>
    public string? LinkedCaseReference { get; set; }

    public string? CaseAssociationUnavailableReason { get; set; }

    public Guid? CaseAssociationUnavailableCaseId { get; set; }

    public string OperationKey { get; set; } = StaffPageModel.NewOperationKey();

    public string? Message { get; set; }

    /// <summary>The enabled staff accounts this Triage may be assigned to, the signed-in account first.</summary>
    public IReadOnlyList<CaseEngineerChoice> EngineerChoices { get; set; } = [];

    /// <summary>The signed-in staff account, marked "(you)" in the roster.</summary>
    public Guid ViewerStaffId { get; set; }

    public string AssigneeChoiceLabel(CaseEngineerChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        return choice.StaffId == ViewerStaffId ? Labels.You(choice.DisplayName) : choice.DisplayName;
    }

    /// <summary>
    /// The Documents tab: the Triage Case's current documents, less its
    /// images (the Images tab's) and any e-mail the Correspondence tab already
    /// lists over the same bytes, as the Case Files section lists them.
    /// </summary>
    public IReadOnlyList<Pegasus.Core.Documents.CaseFile> Files
    {
        get
        {
            var correspondence = Triage.Correspondence
                .Select(email => email.SourceSha256)
                .Where(hash => !string.IsNullOrWhiteSpace(hash))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. Pegasus.Core.Documents.CaseFiles.Current(Triage.Documents)
                .Where(file => !CaseFileAddresses.IsCaseImage(file)
                    && !correspondence.Contains(file.Version.Sha256))];
        }
    }

    /// <summary>
    /// The Images tab's Case images: the Triage Case's current image
    /// documents, such as merged vehicle images, less a photograph its request
    /// carried, which <see cref="EvidenceImages"/> already shows.
    /// </summary>
    public IReadOnlyList<Pegasus.Core.Documents.CaseFile> ImageFiles
    {
        get
        {
            var requestPhotographs = EvidenceImages
                .Select(asset => asset.ContentHash)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. Pegasus.Core.Documents.CaseFiles.Current(Triage.Documents)
                .Where(file => CaseFileAddresses.IsCaseImage(file)
                    && !requestPhotographs.Contains(file.Version.Sha256))];
        }
    }

    /// <summary>The inline preview the viewer reads for one of the Triage Case's files.</summary>
    public string PreviewUrl(Pegasus.Core.Documents.CaseFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return CaseFileAddresses.Preview(Record.CaseId, file);
    }

    /// <summary>The audited download of one of the Triage Case's files.</summary>
    public string DownloadUrl(Pegasus.Core.Documents.CaseFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return $"/Cases/{Record.CaseId:D}/Documents/{file.Occurrence.Id:D}/Download?versionId={file.Version.Id:D}";
    }

    /// <summary>
    /// Where the request came from; a Triage Case staff created directly has
    /// no route evidence and reads as a manual arrival.
    /// </summary>
    public string SourceLabel => Record.Origin is { } origin
        ? SourceChannelLabel(origin.SourceIdentity.Channel)
        : OperatorLabels.WorkCentre.Arrival(CaseArrival.Manual);

    public static string StateLabel(TriageState state) => OperatorLabels.TriageState(state);

    public static string SourceChannelLabel(IntakeSourceChannel channel) =>
        OperatorLabels.SourceChannel(channel);

    public static string RoadworthinessLabel(RoadworthinessFinding finding) => TriageOutcomeReply.Label(finding);

    public static string AssessmentLabel(AssessmentFinding finding) => TriageOutcomeReply.Label(finding);

    public static string EventLabel(string eventType) => eventType switch
    {
        "triage_created" => "Triage created",
        "triage_assigned" => "Assigned",
        "triage_unassigned" => "Unassigned",
        "triage_state_awaiting_information" => "Awaiting information",
        "triage_finding_recorded" => "Finding recorded",
        "triage_finding_superseded" => "Finding superseded",
        "sent_email_evidence_recorded" => "Sent evidence recorded",
        "email_response_evidence_recorded" => "Response evidence recorded",
        "triage_response_linked" => "Response evidence linked",
        "triage_response_unlinked" => "Response evidence unlinked",
        "triage_state_completed" => "Completed",
        "triage_state_cancelled" => "Cancelled",
        "triage_state_open" => "Reopened",
        "triage_case_linked" => "Case linked",
        "triage_case_unlinked" => "Case unlinked",
        "correspondence_moved_to_deleted_items" => OperatorLabels.StaffMail.CaseEmailsMoved,
        "correspondence_move_failed" => OperatorLabels.StaffMail.CaseEmailsNotMoved,
        _ => eventType
    };
}

/// <summary>
/// The Case record's Triage Case members. A Triage Case is a Case with its own
/// lifecycle and no Case workflow, so <c>/Cases/{id}</c> dispatches on the
/// Case's kind: a Triage Case renders its Triage workspace and answers only the
/// <c>Triage*</c> handlers plus the shared WhatsApp tab handlers
/// (<c>WhatsAppTab</c>, <c>LinkWhatsApp</c>, <c>UnlinkWhatsApp</c>); every
/// other Case answers only the Case handlers and those three shared handlers.
/// </summary>
public sealed partial class DetailsModel
{
    private const string TriageHandlerPrefix = "Triage";
    private static readonly HashSet<string> SharedCaseHandlers = new(StringComparer.Ordinal)
    {
        "WhatsAppTab",
        "LinkWhatsApp",
        "UnlinkWhatsApp",
        "DeclaredUploads"
    };

    /// <summary>The Triage Case being rendered, when the Case is one.</summary>
    public TriageCaseView? TriageCase { get; private set; }

    /// <summary>
    /// A <c>Triage*</c> handler answers only on a Triage Case, the shared
    /// handlers (<c>WhatsAppTab</c>, <c>LinkWhatsApp</c>, <c>UnlinkWhatsApp</c>,
    /// <c>DeclaredUploads</c>) answer on either kind, and every other handler
    /// (the section fragment included) answers only on a Case that is not a
    /// Triage Case; the wrong kind is not found. The record's own read
    /// dispatches in <see cref="OnGetAsync"/>.
    /// </summary>
    public override async Task OnPageHandlerExecutionAsync(
        PageHandlerExecutingContext context,
        PageHandlerExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var handlerName = context.HandlerMethod?.Name;
        if (!string.IsNullOrEmpty(handlerName)
            && !SharedCaseHandlers.Contains(handlerName)
            && context.RouteData.Values.TryGetValue("id", out var routeId)
            && Guid.TryParse(Convert.ToString(routeId, System.Globalization.CultureInfo.InvariantCulture), out var caseId))
        {
            var kind = await getCaseKind.ExecuteAsync(caseId, context.HttpContext.RequestAborted);
            var isTriageHandler = handlerName.StartsWith(TriageHandlerPrefix, StringComparison.Ordinal);
            if ((kind == CaseType.Triage) != isTriageHandler)
            {
                context.Result = NotFound();
                return;
            }
        }

        await next();
    }

    /// <summary>The Triage Case's own read on <c>/Cases/{id}</c>.</summary>
    private async Task<IActionResult> GetTriageCaseAsync(
        Guid id,
        ActionActor actor,
        TriageCasePorts ports,
        CancellationToken cancellationToken,
        IReadOnlyList<CaseEngineerChoice>? roster = null)
    {
        if (!await LoadTriageCaseAsync(id, actor, ports, cancellationToken, roster))
        {
            return NotFound();
        }

        var view = TriageCase!;
        view.Message = TempData["TriageStatus"] as string;
        if (TempData["TriageUnavailableCase"] is string unavailableCase)
        {
            var separator = unavailableCase.IndexOf('|', StringComparison.Ordinal);
            if (separator > 0
                && Guid.TryParse(unavailableCase.AsSpan(0, separator), out var parsedCaseId)
                && parsedCaseId != Guid.Empty)
            {
                view.CaseAssociationUnavailableCaseId = parsedCaseId;
                view.CaseAssociationUnavailableReason = unavailableCase[(separator + 1)..];
            }
        }

        return Page();
    }

    /// <summary>
    /// Edit, and Take over: the page then draws the Triage Case in edit mode,
    /// or why it was refused.
    /// </summary>
    public async Task<IActionResult> OnPostTriageEditAsync(
        Guid id,
        long expectedVersion,
        bool takeOver,
        [FromServices] TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        EditScopeLease? claimed = null;
        try
        {
            claimed = await ports.Editing.ClaimAsync(
                EditScopeKind.Triage, id, expectedVersion, takeOver, actor, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(
                string.Empty,
                await ports.Editing.RefusalAsync(EditScopeKind.Triage, id, actor, exception, cancellationToken)
                    ?? exception.Message);
        }

        var page = await GetTriageCaseAsync(id, actor, ports, cancellationToken);
        if (claimed is not null && TriageCase is { Editing: null })
        {
            // The record stopped taking changes as Edit was pressed.
            await ports.Editing.ReleaseAsync(
                EditScopeKind.Triage, id, claimed.Token, actor, CancellationToken.None);
        }
        return page;
    }

    public async Task<IActionResult> OnPostTriageCancelEditAsync(
        Guid id, string? editLeaseToken, [FromServices] RecordEditSession editing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        await editing.ReleaseAsync(EditScopeKind.Triage, id, editLeaseToken, actor, cancellationToken);
        return RedirectToPage(new { id });
    }

    /// <summary>The release a leaving page beacons: 204 whether or not a scope was still there.</summary>
    public async Task<IActionResult> OnPostTriageReleaseScopeBeaconAsync(
        Guid id, string? editLeaseToken, [FromServices] RecordEditSession editing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        await editing.ReleaseAsync(EditScopeKind.Triage, id, editLeaseToken, actor, cancellationToken);
        return new NoContentResult();
    }

    public async Task<IActionResult> OnPostTriageHeartbeatEditAsync(
        Guid id, string? editLeaseToken, [FromServices] RecordEditSession editing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        return TryGetTriageActor(out var actor)
            ? await editing.HeartbeatAsync(EditScopeKind.Triage, id, editLeaseToken, actor, cancellationToken)
            : Forbid();
    }

    /// <summary>Ask to edit: a script post answers the state as JSON; a plain post redraws the page.</summary>
    public async Task<IActionResult> OnPostTriageRequestEditAsync(
        Guid id,
        long expectedVersion,
        string? operationKey,
        [FromServices] RecordEditSession editing,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var state = await editing.AskAsync(
                EditScopeKind.Triage, id, expectedVersion, operationKey, actor, cancellationToken);
            return state is null
                ? NotFound()
                : IsScriptRequest ? new JsonResult(new { state }) : RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    public async Task<IActionResult> OnPostTriageAnswerEditRequestAsync(
        Guid id,
        Guid requestId,
        string? answer,
        string? editLeaseToken,
        [FromServices] RecordEditSession editing,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            return await editing.AnswerAsync(
                EditScopeKind.Triage, id, requestId, answer, editLeaseToken, IsScriptRequest, actor, cancellationToken)
                ?? RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    public async Task<IActionResult> OnPostTriageWatchEditRequestAsync(
        Guid id, string? stamp, [FromServices] RecordEditSession editing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(editing);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            return await editing.WatchAsync(EditScopeKind.Triage, id, stamp, actor, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    /// <summary>
    /// One staff action on the Triage, made under the edit scope the page
    /// holds and keeping it, unless the action closes the record. A note needs
    /// no scope, as a Case note needs none; Reopen, offered on a closed record
    /// without Edit, holds the scope for that one command, as a closed Case's
    /// reopen holds its lease. Complete carries no reason. Record finding may also
    /// complete the Triage (its Complete Triage tickbox), as a second save on
    /// the version the first left, and may open the reply composer (Reply
    /// with finding).
    /// </summary>
    public async Task<IActionResult> OnPostTriageActionAsync(
        Guid id,
        string actionName,
        long expectedVersion,
        string operationKey,
        string? reason,
        RoadworthinessFinding? roadworthiness,
        AssessmentFinding? assessment,
        Guid? supersedesFindingId,
        string? responseCandidate,
        Guid? sentEvidenceId,
        Guid? caseId,
        string? caseReference,
        Guid? assigneeId,
        string? note,
        string? editLeaseToken,
        [FromServices] TriageCasePorts ports,
        CancellationToken cancellationToken,
        bool completeTriage = false,
        bool replyWithFinding = false)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (!TryGetTriageActor(out var actionActor))
        {
            return Forbid();
        }

        if (actionName is "link_case" or "unlink_case")
        {
            // Link case names the Case by its Case / PO; Unlink case posts the
            // linked Case's id.
            var targetCaseId = actionName == "link_case"
                ? await ResolveTriageLinkTargetAsync(caseReference, actionActor, ports, cancellationToken)
                : caseId;
            return await ExecuteTriageCaseAssociationAsync(
                linking: actionName == "link_case",
                id,
                targetCaseId ?? Guid.Empty,
                expectedVersion,
                actionActor,
                operationKey,
                reason ?? string.Empty,
                editLeaseToken,
                ports,
                cancellationToken);
        }

        // The assignee is chosen from the eligible roster, never defaulted to
        // whoever is signed in; a choice outside the roster is no choice.
        CaseEngineerChoice? assignee = null;
        IReadOnlyList<CaseEngineerChoice>? roster = null;
        if (actionName == "assign")
        {
            roster = await ports.EngineerChoices.GetAsync(actionActor, cancellationToken);
            assignee = roster.FirstOrDefault(choice => choice.StaffId == assigneeId);
            if (assignee is null)
            {
                ModelState.AddModelError("assigneeId", Labels.ChooseAssignee);
                return await GetTriageCaseAsync(id, actionActor, ports, cancellationToken, roster);
            }
        }

        async Task<(string Message, bool Applied, bool Forbidden)> ApplyAsync(string name, long version, string key)
        {
            Task<string> RunAsync(string token) => ExecuteTriageActionAsync(
                name,
                id,
                version,
                actionActor,
                key,
                token,
                reason ?? string.Empty,
                roadworthiness,
                assessment,
                supersedesFindingId,
                responseCandidate,
                sentEvidenceId,
                assignee,
                note,
                ports,
                cancellationToken);
            string message;
            var applied = false;
            try
            {
                message = name == "reopen"
                    ? await ports.OneCommandEdit.RunScopeAsync(
                        EditScopeKind.Triage, id, version, editLeaseToken, actionActor, key, RunAsync, cancellationToken)
                    : await RunAsync(editLeaseToken ?? string.Empty);
                applied = true;
            }
            catch (StaffAuthorizationException)
            {
                return (string.Empty, false, true);
            }
            catch (TriageVersionConflictException)
            {
                message = RecordEditSession.Changed(EditScopeKind.Triage);
            }
            catch (Exception exception) when (IsExpectedTriageRefusal(exception))
            {
                // A stale post is told the record changed, never Core's own
                // sentence about a state the operator did not see.
                message = await ports.Editing.RefusalAsync(
                        EditScopeKind.Triage, id, actionActor, exception, cancellationToken)
                    ?? ((await ports.GetTriage.ExecuteAsync(new(id, actionActor), cancellationToken))
                            is { } current && current.Record.Version != version
                        ? RecordEditSession.Changed(EditScopeKind.Triage)
                        : RefusalText.WithoutParameterTail(exception));
            }

            return (message, applied, false);
        }

        var (notice, applied, forbidden) = await ApplyAsync(actionName, expectedVersion, operationKey);
        if (forbidden)
        {
            return Forbid();
        }
        var completed = applied && actionName == "complete";
        if (applied && completeTriage && actionName is "record_finding" or "supersede_finding")
        {
            // Complete Triage ticked: complete on the version the finding left,
            // under a key derived from the post's own, so a repeated post
            // replays both saves rather than completing twice.
            var recorded = await ports.GetTriage.ExecuteAsync(new(id, actionActor), cancellationToken);
            if (recorded is { Record.State: TriageState.FindingRecorded })
            {
                var completion = await ApplyAsync("complete", recorded.Record.Version, operationKey + CompleteSuffix);
                if (completion.Forbidden)
                {
                    return Forbid();
                }

                (notice, completed) = (completion.Message, completion.Applied);
            }
            else if (recorded is { Record.State: TriageState.Completed })
            {
                completed = true;
            }
        }

        if (!await LoadTriageCaseAsync(id, actionActor, ports, cancellationToken, roster))
        {
            return NotFound();
        }

        TriageCase!.Message = notice;
        TriageCase.OperationKey = applied ? NewOperationKey() : operationKey;
        TriageCase.ComposerOpensOnLoad = completed && replyWithFinding && TriageCase.OffersReply;
        TriageCase.NoticeOffersReply = completed && !TriageCase.ComposerOpensOnLoad && TriageCase.OffersReply;
        return Page();
    }

    /// <summary>The suffix of the key Record finding's Complete Triage tickbox completes under.</summary>
    private const string CompleteSuffix = ":complete";

    /// <summary>Runs the named action with the scope token and returns its notice.</summary>
    private static async Task<string> ExecuteTriageActionAsync(
        string actionName,
        Guid id,
        long expectedVersion,
        ActionActor actor,
        string operationKey,
        string editLeaseToken,
        string reason,
        RoadworthinessFinding? roadworthiness,
        AssessmentFinding? assessment,
        Guid? supersedesFindingId,
        string? responseCandidate,
        Guid? sentEvidenceId,
        CaseEngineerChoice? assignee,
        string? note,
        TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        var mutation = new TriageMutationRequest(id, expectedVersion, actor, operationKey, reason)
        {
            EditLeaseToken = editLeaseToken
        };
        var transition = new TriageTransitionRequest(id, expectedVersion, actor, operationKey)
        {
            EditLeaseToken = editLeaseToken
        };
        switch (actionName)
        {
            case "assign":
                await ports.Assign.ExecuteAsync(
                    new(id, expectedVersion, assignee!.StaffId, actor, operationKey, string.Empty)
                    {
                        EditLeaseToken = editLeaseToken
                    },
                    cancellationToken);
                return Labels.AssignedTo(assignee.DisplayName);
            case "unassign":
                await ports.Unassign.ExecuteAsync(transition, cancellationToken);
                return Labels.Unassigned;
            case "note":
                await ports.AddNote.ExecuteAsync(
                    new(id, expectedVersion, actor, operationKey, note ?? string.Empty),
                    cancellationToken);
                return Labels.NoteAdded;
            case "record_finding":
                await ports.RecordFinding.ExecuteAsync(
                    new(id, expectedVersion, actor, operationKey, reason, roadworthiness, assessment, null)
                    {
                        EditLeaseToken = editLeaseToken
                    },
                    cancellationToken);
                return Labels.FindingRecorded;
            case "supersede_finding":
                await ports.SupersedeFinding.ExecuteAsync(
                    new(id, expectedVersion, actor, operationKey, reason, roadworthiness, assessment, supersedesFindingId)
                    {
                        EditLeaseToken = editLeaseToken
                    },
                    cancellationToken);
                return Labels.FindingRecorded;
            case "link_response":
            {
                var candidate = ParseTriageResponseCandidate(responseCandidate);
                await ports.LinkResponseEvidence.ExecuteAsync(
                    new(id, candidate.PollOutcomeId, candidate.SentEvidenceId, expectedVersion, actor, operationKey, reason)
                    {
                        EditLeaseToken = editLeaseToken
                    },
                    cancellationToken);
                return Labels.ResponseLinked;
            }
            case "unlink_response":
                await ports.UnlinkResponseEvidence.ExecuteAsync(
                    new(id, sentEvidenceId ?? Guid.Empty, expectedVersion, actor, operationKey, reason)
                    {
                        EditLeaseToken = editLeaseToken
                    },
                    cancellationToken);
                return Labels.ResponseUnlinked;
            case "complete":
                await ports.Complete.ExecuteAsync(transition, cancellationToken);
                return Labels.Completed;
            case "cancel":
                await ports.Cancel.ExecuteAsync(mutation, cancellationToken);
                return Labels.Cancelled;
            case "reopen":
                await ports.Reopen.ExecuteAsync(mutation, cancellationToken);
                return Labels.Reopened;
            default:
                throw new ArgumentException("The requested Triage action is not supported.");
        }
    }

    /// <summary>
    /// The composer's send: the chaser until the finding is recorded, Reply
    /// with finding once Completed. The purpose is the state's, never the form's.
    /// </summary>
    public async Task<IActionResult> OnPostTriageSendReplyAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        List<string>? to,
        List<string>? cc,
        string? subject,
        string? body,
        List<string>? selectedAttachments,
        Guid? fromMailboxId,
        bool deleteCaseCorrespondence,
        [FromServices] TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ports);
        // The composer posts one box per address; the reply reads
        // them as the one list they were.
        var toText = Joined(to);
        var ccText = Joined(cc);
        if (!TryGetTriageActor(out var actionActor))
        {
            return Forbid();
        }

        try
        {
            StaffAuthorization.Require(actionActor, StaffAccessRight.PerformCasework);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        if (ports.RetainedMail is null || ports.StaffMailSend is null || ports.ApprovedMailboxes is null
            || ports.AttachmentResolver is null)
        {
            return NotFound();
        }

        var triage = await ports.GetTriage.ExecuteAsync(new(id, actionActor), cancellationToken);
        if (triage is null)
        {
            return NotFound();
        }

        // A refused send redisplays what the operator typed, never the
        // template again.
        // The Delete case correspondence tick is not among it: a refused send
        // comes back unticked.
        var draft = new TriageReplyDraft(
            toText, ccText, subject, body, selectedAttachments ?? [], fromMailboxId);

        // A reply answers the mailbox request a Triage Case was opened from.
        if (triage.Record.Origin is not { } origin
            || origin.SourceIdentity.Channel != IntakeSourceChannel.Mailbox)
        {
            ModelState.AddModelError(string.Empty, Labels.ReplyNeedsEmail);
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }

        if (TriageLifecycleRules.ReplyPurpose(triage.Record.State) is not { } purpose)
        {
            ModelState.AddModelError(string.Empty, Labels.NoReplyWhenCancelled);
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }

        // A repeated post, or a page opened before the outcome reply was sent,
        // lands on the sent reply rather than sending it twice.
        if (TriageLifecycleRules.OutcomeReplySent(triage))
        {
            TempData["TriageStatus"] = Labels.Sent(purpose);
            return RedirectToPage(new { id });
        }

        if (triage.Record.Version != expectedVersion)
        {
            ModelState.AddModelError(
                string.Empty,
                "The triage record changed while this was being prepared. Reload the record and try again.");
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }

        // A refusal redraws the composer from this read, its conversation included.
        var detail = await ports.RetainedMail.ExecuteByOriginReceiptAsync(
            actionActor,
            origin.ReceiptId,
            withConversation: true,
            cancellationToken);
        if (detail is null)
        {
            ModelState.AddModelError(string.Empty, "Originating retained message was not found.");
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }

        var answer = (await StaffMailAnswer.ForMessageAsync(
            detail, ports.ApprovedMailboxes, cancellationToken)).Reply;
        var mailbox = answer.Sender(fromMailboxId);
        // A refusal before the send redraws with what this request has read.
        var resolved = new TriageResolvedReply(detail, answer);
        if (!answer.CanSend)
        {
            ModelState.AddModelError(
                string.Empty,
                "No approved mailbox with staff send capability is available for this origin.");
            return await ReloadTriageCaseAsync(
                id, actionActor, ports, draft, cancellationToken, resolved);
        }
        if (mailbox is null)
        {
            ModelState.AddModelError(nameof(fromMailboxId), new CaseMailSenderRequiredException().Message);
            return await ReloadTriageCaseAsync(
                id, actionActor, ports, draft, cancellationToken, resolved);
        }

        if (!IsRetainedTriageOperationKey(operationKey, detail.Summary.Id))
        {
            ModelState.AddModelError(
                nameof(operationKey),
                "The send operation key is invalid or has expired.");
            return await ReloadTriageCaseAsync(
                id, actionActor, ports, draft, cancellationToken, resolved);
        }

        var toRecipients = StaffMailReplyRecipients.ParseValid(toText);
        if (toRecipients.Length == 0)
        {
            toRecipients = StaffMailReplyRecipients.TriageReply(detail);
        }
        var ccRecipients = StaffMailReplyRecipients.ParseValid(ccText);

        if (toRecipients.Length == 0)
        {
            ModelState.AddModelError(nameof(to), "At least one recipient is required.");
        }
        if (string.IsNullOrWhiteSpace(subject))
        {
            ModelState.AddModelError(nameof(subject), "A subject is required.");
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            ModelState.AddModelError(nameof(body), "A message is required.");
        }

        IReadOnlyList<StaffMailAttachment> attachments = [];
        try
        {
            attachments = await ports.AttachmentResolver.ResolveIntakeAsync(
                actionActor, origin.ReceiptId, draft.Attachments,
                cancellationToken);
        }
        catch (StaffMailAttachmentSelectionException exception)
        {
            ModelState.AddModelError(nameof(selectedAttachments), exception.Message);
        }

        if (!ModelState.IsValid)
        {
            return await ReloadTriageCaseAsync(
                id, actionActor, ports, draft, cancellationToken, resolved);
        }

        var original = new StaffMailOriginalMessage(
            detail.Summary.Id,
            detail.Summary.MailboxId,
            detail.ImmutableMessageId,
            detail.InternetMessageId,
            detail.ConversationId);

        var command = new StaffMailSendCommand(
            Actor: actionActor,
            ApprovedMailboxId: mailbox.Id,
            ExpectedMailboxGeneration: mailbox.Generation,
            Purpose: purpose,
            ContextId: triage.Record.CaseId,
            ExpectedContextVersion: triage.Record.Version,
            ComposeMode: StaffMailComposeMode.Reply,
            OriginalMessage: original,
            To: toRecipients,
            Cc: ccRecipients,
            Subject: subject!.Trim(),
            Body: body!.Trim(),
            Attachments: attachments,
            OperationKey: operationKey.Trim(),
            // Reply with finding alone offers the tick; the chaser never carries it.
            TidiesCaseCorrespondence: deleteCaseCorrespondence
                && purpose == StaffMailPurpose.TriageOutcomeReply);

        try
        {
            var operation = await ports.StaffMailSend.SendAsync(command, cancellationToken);
            TempData["TriageStatus"] = operation.State == StaffMailState.Sent
                ? Labels.Sent(purpose)
                : Labels.SendStatus(purpose, operation.State);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (StaffMailOutcomeUnknownException exception)
        {
            // Recorded Unknown: the record says so beside its Latest send
            // status, never the error page.
            Pegasus.Web.Pages.Mail.StaffMailSendLog.OutcomeUnknown(
                logger, exception.Operation.Id, exception.Operation.ApprovedMailboxId, exception);
            TempData["TriageStatus"] = CaseWorkspaceLabels.ReportDelivery.SendUnknown;
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, RefusalText.WithoutParameterTail(exception));
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            var currentOperation = await ports.StaffMailSend.GetLatestForOriginalAsync(
                actionActor,
                detail.Summary.Id,
                cancellationToken);
            if (!IsActiveTriageMailOperation(currentOperation))
            {
                throw;
            }
            ModelState.AddModelError(
                string.Empty,
                "The existing correspondence operation must finish or be resolved before another action.");
            return await ReloadTriageCaseAsync(id, actionActor, ports, draft, cancellationToken);
        }

        return RedirectToPage(new { id });
    }

    /// <summary>What the operator posted in the reply form, kept on a refused send's redisplay.</summary>
    private static string? Joined(List<string>? values) =>
        values is { Count: > 0 }
            ? string.Join("; ", values.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()))
            : null;

    private sealed record TriageReplyDraft(
        string? To,
        string? Cc,
        string? Subject,
        string? Body,
        IReadOnlyList<string> Attachments,
        Guid? FromMailboxId);

    /// <summary>The page again after a refused send, with the composer open on what was posted.</summary>
    private async Task<IActionResult> ReloadTriageCaseAsync(
        Guid id,
        ActionActor actor,
        TriageCasePorts ports,
        TriageReplyDraft draft,
        CancellationToken cancellationToken,
        TriageResolvedReply? resolved = null)
    {
        if (!await LoadTriageCaseAsync(id, actor, ports, cancellationToken, resolvedReply: resolved))
        {
            return NotFound();
        }

        var view = TriageCase!;
        view.ReplyTo = draft.To;
        view.ReplyCc = draft.Cc;
        view.ReplySubject = draft.Subject;
        view.ReplyBody = draft.Body;
        view.SelectedAttachments = draft.Attachments;
        view.ReplyFromMailboxId = draft.FromMailboxId;
        view.ReplyRefused = true;
        view.ComposerOpensOnLoad = view.OffersComposer;
        return Page();
    }

    /// <summary>
    /// The origin message and who answers it a refused reply already read,
    /// which its redisplay does not read again.
    /// </summary>
    private sealed record TriageResolvedReply(RetainedMailDetail Detail, StaffMailAnswer Answer);

    private async Task<bool> LoadTriageCaseAsync(
        Guid id,
        ActionActor actor,
        TriageCasePorts ports,
        CancellationToken cancellationToken,
        IReadOnlyList<CaseEngineerChoice>? roster = null,
        TriageResolvedReply? resolvedReply = null)
    {
        if (id == Guid.Empty)
        {
            return false;
        }

        var triage = await ports.GetTriage.ExecuteAsync(new(id, actor), cancellationToken);
        if (triage is null)
        {
            return false;
        }

        var view = new TriageCaseView(triage);
        TriageCase = view;
        view.ActiveFindings = TriageOutcomeReply.ActiveFindings(triage.Findings);
        // A Completed record takes one change, the correction of its finding.
        if (TriageLifecycleRules.ActiveStates.Contains(triage.Record.State)
            || (triage.Record.State == TriageState.Completed && view.CurrentFinding is not null))
        {
            view.Editing = await ports.Editing.DescribeAsync(
                EditScopeKind.Triage,
                id,
                triage.Record.Version,
                await ports.Editing.ReadAsync(EditScopeKind.Triage, id, actor, cancellationToken),
                actor,
                cancellationToken);
        }
        _triageDeclaredUploads = await ReadDeclaredUploadsAsync(id, cancellationToken);
        if (WhatsAppConfigured)
        {
            WhatsAppLinkedCount = await readCaseWhatsApp!.CountAsync(actor, id, cancellationToken);
        }
        var origin = triage.Record.Origin;
        // The request's photographs are the whole subject of the assessment.
        // No rights guard here: GetTriage above already required the same
        // PerformCasework right from the same actor, so this cannot be
        // reached without it.
        var receipt = origin is null
            ? null
            : await ports.GetIntake.ExecuteAsync(
                new(origin.ReceiptId, actor),
                cancellationToken);
        view.EvidenceImages = receipt is null
            ? []
            : InstructionEvidenceImages.Servable(receipt.AssetRecords);
        view.SourceIsEmail = receipt is not null && !string.IsNullOrWhiteSpace(receipt.MediaType)
            ? UnidentifiedMediaKindPolicy.Classify(
                receipt.SourceIdentity.Channel,
                receipt.MediaType) == UnidentifiedMediaKind.Email
            : origin?.SourceIdentity.Channel == IntakeSourceChannel.Mailbox;

        // One roster read serves the assignee's name and the Assign dialog,
        // with the signed-in account first; Assign has already read it.
        _ = Guid.TryParse(actor.SubjectId, out var viewerStaffId);
        roster ??= await ports.EngineerChoices.GetAsync(actor, cancellationToken);
        view.ViewerStaffId = viewerStaffId;
        view.EngineerChoices = [.. roster.OrderBy(choice => choice.StaffId == viewerStaffId ? 0 : 1)];
        view.AssigneeName = triage.Record.AssigneeId is { } assigneeId
            ? roster.FirstOrDefault(choice => choice.StaffId == assigneeId)?.DisplayName ?? "Assigned"
            : null;

        if (triage.Record.LinkedInstructionCaseId is { } linkedCaseId)
        {
            var linkedCase = await ports.GetCaseHeader.ExecuteAsync(
                new(linkedCaseId, actor),
                cancellationToken);
            if (linkedCase is null)
            {
                view.CaseAssociationUnavailableReason =
                    "The linked case is unavailable. Case association is read-only.";
                view.CaseAssociationUnavailableCaseId = linkedCaseId;
            }
            else
            {
                view.LinkedCaseReference = linkedCase.Summary.Reference;
                if (linkedCase.ActiveEditLease is { } activeLease)
                {
                    view.CaseAssociationUnavailableReason = await DescribeTriageCaseHeldAsync(
                        activeLease,
                        actor,
                        ports,
                        cancellationToken);
                    view.CaseAssociationUnavailableCaseId = linkedCaseId;
                }
            }
        }

        if (origin is { SourceIdentity.Channel: IntakeSourceChannel.Mailbox }
            && ports.RetainedMail is not null
            && ports.StaffMailSend is not null
            && ports.ApprovedMailboxes is not null)
        {
            view.RetainedMail = resolvedReply?.Detail
                ?? await ports.RetainedMail.ExecuteByOriginReceiptAsync(
                    actor,
                    origin.ReceiptId,
                    withConversation: view.ReplyPurpose is not null && !view.OutcomeReplySent,
                    cancellationToken);
            if (view.RetainedMail is { } retainedMail)
            {
                if (ports.AttachmentResolver is not null)
                {
                    // The receipt read above is the one the attachment list is drawn from.
                    view.AvailableAttachments = receipt is null
                        ? await ports.AttachmentResolver.ListIntakeAsync(
                            actor, origin.ReceiptId, cancellationToken)
                        : await ports.AttachmentResolver.ListIntakeAsync(
                            actor, receipt, cancellationToken);
                }
                view.ReplyOperation = await ports.StaffMailSend.GetLatestForOriginalAsync(
                    actor,
                    retainedMail.Summary.Id,
                    cancellationToken);
                view.ReplyOperationBlocked = IsActiveTriageMailOperation(view.ReplyOperation);
                view.ReplyOperationKey = NewRetainedTriageOperationKey(retainedMail.Summary.Id);

                view.ReplyAnswer = resolvedReply is not null
                    ? resolvedReply.Answer
                    : (await StaffMailAnswer.ForMessageAsync(
                        retainedMail, ports.ApprovedMailboxes, cancellationToken)).Reply;
                // With no default mailbox that can send, staff start on the
                // Principal's Send from (operator, 3 November 2026).
                if (ports.CaseInstructions is { } caseInstructions)
                {
                    view.ReplyAnswer = await view.ReplyAnswer.OrSendFromAsync(
                        caseInstructions, triage.Record.CaseId, cancellationToken);
                }

                var replyRecipients = StaffMailReplyRecipients.TriageReply(retainedMail);
                view.ReplyTo = string.Join("; ", replyRecipients.Select(r => r.Address));
                view.ReplySubject = TriageReplySubject(retainedMail.Summary);
                if (view.OffersComposer)
                {
                    view.ReplyConversation = MailConversation.Rows(retainedMail, ports.AsSentRenderer?.Version);
                }
                if (view.OffersReply)
                {
                    // The Administrator's saved template, or the built-in body
                    // until one is saved.
                    view.ReplyBody = await ports.RenderTemplate.ExecuteAsync(
                        actor,
                        EmailTemplatePurpose.TriageOutcomeReply,
                        new TriageOutcomeReply(
                            triage.Record.NormalizedVehicleRegistration,
                            view.CurrentFinding).Values(),
                        cancellationToken);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The Link case dialog's Case / PO option list, fetched as staff type.
    /// Choosing an option fills the field; the dialog's own form posts it.
    /// </summary>
    public async Task<IActionResult> OnGetTriageLinkCaseOptionsAsync(
        Guid id,
        string? q,
        [FromServices] TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ports);
        if (!TryGetTriageActor(out var actor))
        {
            return Forbid();
        }

        IReadOnlyList<CaseSearchItem> items = [];
        var term = q?.Trim();
        if (!string.IsNullOrWhiteSpace(term) && term.Length <= 300)
        {
            items = (await ports.SearchCases.ExecuteAsync(
                new(actor, new CaseSearchFilters(Query: term), PageSize: 10),
                cancellationToken)).Items;
        }

        return Partial(
            "/Pages/Shared/_CaseOptions.cshtml",
            new CaseOptions(
                items.Select(item => new CaseOption(item.Reference, item.Registration, item.Claimant)).ToList(),
                IdPrefix: "triage-link-case-option"));
    }

    /// <summary>The Case a typed Case / PO reference names exactly; null when it names none.</summary>
    private static async Task<Guid?> ResolveTriageLinkTargetAsync(
        string? reference,
        ActionActor actor,
        TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        var value = reference?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100)
        {
            return null;
        }

        var matches = await ports.SearchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(CaseReference: value), PageSize: 2),
            cancellationToken);
        return matches.Items
            .SingleOrDefault(item => string.Equals(item.Reference, value, StringComparison.OrdinalIgnoreCase))
            ?.CaseId;
    }

    /// <summary>
    /// Link case and Unlink case: the Triage edit scope the page holds and the
    /// instruction Case's edit lease, claimed here for this one command, both
    /// checked by Core; neither stands in for the other.
    /// </summary>
    private async Task<IActionResult> ExecuteTriageCaseAssociationAsync(
        bool linking,
        Guid triageCaseId,
        Guid caseId,
        long expectedTriageVersion,
        ActionActor actor,
        string operationKey,
        string reason,
        string? editLeaseToken,
        TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty
            || !Guid.TryParseExact(operationKey, "N", out var operationId))
        {
            TempData["TriageStatus"] =
                "A valid case and operation identity are required.";
            return RedirectToPage(new { id = triageCaseId });
        }

        CaseEditLease? lease = null;
        var linked = false;
        try
        {
            // Proved before the instruction Case is claimed for it.
            await ports.Editing.RequireAsync(
                EditScopeKind.Triage, triageCaseId, editLeaseToken, actor, cancellationToken);
            var targetCase = await ports.GetCaseHeader.ExecuteAsync(
                new(caseId, actor),
                cancellationToken)
                ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");
            if (targetCase.ActiveEditLease is { } activeLease)
            {
                var unavailableReason = await DescribeTriageCaseHeldAsync(
                    activeLease,
                    actor,
                    ports,
                    cancellationToken);
                TempData["TriageStatus"] = unavailableReason;
                TempData["TriageUnavailableCase"] =
                    $"{caseId:D}|{unavailableReason}";
                return RedirectToPage(new { id = triageCaseId });
            }

            lease = await ports.CaseLeases.ClaimAsync(
                new(
                    caseId,
                    targetCase.Workflow.Version,
                    actor,
                    $"triage-association-claim:{operationId:N}"),
                cancellationToken);
            var request = new TriageCaseLinkRequest(
                triageCaseId,
                caseId,
                expectedTriageVersion,
                lease.Version,
                actor,
                operationId.ToString("N"),
                reason,
                lease.Token)
            {
                EditLeaseToken = editLeaseToken!
            };
            if (linking)
            {
                await ports.LinkCase.ExecuteAsync(request, cancellationToken);
            }
            else
            {
                await ports.UnlinkCase.ExecuteAsync(request, cancellationToken);
            }

            linked = true;
            TempData["TriageStatus"] = linking ? Labels.CaseLinked : Labels.CaseUnlinked;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception)
            when (exception is EditScopeConflictException or EditScopeExpiredException)
        {
            TempData["TriageStatus"] = await ports.Editing.RefusalAsync(
                EditScopeKind.Triage, triageCaseId, actor, exception, cancellationToken);
        }
        catch (TriageVersionConflictException)
        {
            TempData["TriageStatus"] = RecordEditSession.Changed(EditScopeKind.Triage);
        }
        catch (Exception exception) when (IsExpectedTriageRefusal(exception))
        {
            var unavailableReason = TriageRefusalMessage(exception);
            TempData["TriageStatus"] = unavailableReason;
            if (exception is CaseEditLeaseConflictException)
            {
                TempData["TriageUnavailableCase"] =
                    $"{caseId:D}|{unavailableReason}";
            }
        }
        finally
        {
            if (lease is not null && !linked)
            {
                try
                {
                    await ports.CaseLeases.ReleaseAsync(
                        new(lease.CaseId, actor, $"triage-association-release:{operationId:N}", lease.Token),
                        CancellationToken.None);
                }
                catch (Exception exception) when (IsExpectedTriageRefusal(exception))
                {
                    TempData["TriageStatus"] =
                        "The case association was not changed and its temporary edit authority could not be released immediately.";
                }
            }
        }

        return RedirectToPage(new { id = triageCaseId });
    }

    /// <summary>A staff actor whose subject is a staff account identity.</summary>
    private bool TryGetTriageActor(out ActionActor actor)
    {
        if (TryGetActor(out var resolved)
            && Guid.TryParse(resolved.SubjectId, out var staffId)
            && staffId != Guid.Empty)
        {
            actor = resolved;
            return true;
        }

        actor = null!;
        return false;
    }

    private static (Guid PollOutcomeId, Guid SentEvidenceId) ParseTriageResponseCandidate(
        string? value)
    {
        var parts = value?.Split('|', 2, StringSplitOptions.TrimEntries);
        if (parts is not { Length: 2 }
            || !Guid.TryParse(parts[0], out var pollOutcomeId)
            || pollOutcomeId == Guid.Empty
            || !Guid.TryParse(parts[1], out var sentEvidenceId)
            || sentEvidenceId == Guid.Empty)
        {
            throw new ArgumentException(
                "Select an authoritative approved-mailbox response candidate.",
                nameof(value));
        }

        return (pollOutcomeId, sentEvidenceId);
    }

    /// <summary>
    /// One wording and one clock for the case-edit disclosure, shared with the case workspace, so
    /// Triage never renders a subject identifier or a server-local time.
    /// </summary>
    private static async Task<string> DescribeTriageCaseHeldAsync(
        CaseEditLeaseSnapshot activeLease,
        ActionActor actor,
        TriageCasePorts ports,
        CancellationToken cancellationToken)
    {
        var isSelf = CaseEditAuthority.IsHolder(
            activeLease.HolderKind,
            activeLease.Holder,
            actor);
        var holder = isSelf
            ? CaseEditAuthorityHolder.Unnamed
            : await ports.DescribeEditAuthorityHolder.ExecuteAsync(
                activeLease.HolderKind,
                activeLease.Holder,
                actor,
                cancellationToken);
        return EditModeDisplay.CaseHeldBy(holder, isSelf);
    }

    /// <summary>
    /// Refusals reaching the operator are settled copy: a Core message names the case identifier
    /// and the internal edit-authority vocabulary, and neither belongs on the page.
    /// </summary>
    private static string TriageRefusalMessage(Exception exception) => exception switch
    {
        CaseEditLeaseConflictException =>
            "Case editing is unavailable because another member of staff is editing this case.",
        CaseEditLeaseExpiredException =>
            "Case editing is no longer available for this attempt. Reload the record and try again.",
        CaseVersionConflictException =>
            "The case changed while this was being prepared. Reload the record and try again.",
        _ => "The Triage action was not applied. Reload the record and try again."
    };

    private static string NewRetainedTriageOperationKey(Guid retainedMessageId) =>
        $"retained:{retainedMessageId:N}:{Guid.NewGuid():N}";

    private static bool IsRetainedTriageOperationKey(string? value, Guid retainedMessageId)
    {
        var prefix = $"retained:{retainedMessageId:N}:";
        return value is not null
            && value.StartsWith(prefix, StringComparison.Ordinal)
            && Guid.TryParseExact(value[prefix.Length..], "N", out _);
    }

    /// <summary>
    /// A send still under way blocks another reply. An Unknown send does not:
    /// it stays Unknown until the Sent Items check finds it, and staff may send
    /// again under a new operation key, as on the Inbox reply.
    /// </summary>
    private static bool IsActiveTriageMailOperation(StaffMailOperation? operation) =>
        StaffMailOperations.IsActive(operation);

    private static string TriageReplySubject(RetainedMailSummary summary) =>
        StaffMailReplySubject.For(summary.Subject, summary.SenderAddress, summary.EffectiveSenderAddress);

    private static bool IsExpectedTriageRefusal(Exception exception) => exception is
        ArgumentException or InvalidOperationException or KeyNotFoundException;
}
