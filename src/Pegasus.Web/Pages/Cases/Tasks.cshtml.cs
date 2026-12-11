using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Case workspace's due work: manual chases and the report-Sent evidence links
/// that drive chasing. Every action redirects back to the workspace.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class TasksModel(
    IRecordManualCaseChase recordManualCaseChase,
    IAddCaseNote addCaseNote,
    ILinkReportEvidence linkReportEvidence,
    MarkReportSent markReportSent,
    IUnlinkReportEvidence unlinkReportEvidence,
    TimeProvider timeProvider,
    ICaseWorkflowQueries workflows,
    CaseEditLeases leases,
    ILogger<TasksModel> logger) : CaseMutationPageModel(logger), Pegasus.Web.Presentation.IShellFreeGet
{
    /// <summary>
    /// Linking report evidence inside the edit session keeps it (operator,
    /// 9 October 2026).
    /// </summary>
    protected override (ICaseWorkflowQueries Workflows, CaseEditLeases Leases)? LeaseReclaim => (workflows, leases);

    public IActionResult OnGet() => NotFound();

    // These retired task actions must refuse direct posts as well as disappear
    // from the workspace. Razor Pages otherwise answers an unknown handler
    // with an empty success response.
    public IActionResult OnPostCreateTask() => NotFound();
    public IActionResult OnPostAssignTask() => NotFound();
    public IActionResult OnPostCompleteTask() => NotFound();
    public IActionResult OnPostCancelTask() => NotFound();

    /// <summary>
    /// A note takes no edit lease and no expected version: it adds to the case's
    /// record rather than changing the case, so it must not contend with an
    /// engineer editing the same case.
    /// </summary>
    public async Task<IActionResult> OnPostAddNoteAsync(
        Guid id,
        string operationKey,
        string note,
        bool pin,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await addCaseNote.ExecuteAsync(new(id, actor, operationKey, note) { Pin = pin }, cancellationToken);
            TempData["CaseStatus"] = pin
                ? Pegasus.Web.Presentation.CaseWorkspaceLabels.PinnedNotes.AddedAndPinnedNotice
                : Pegasus.Web.Presentation.CaseWorkspaceLabels.PinnedNotes.AddedNotice;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            TempData["CaseError"] = "The note was not added.";
        }

        return RedirectToNotes(id);
    }

    /// <summary>The Notes section is where a note or a chase is read back.</summary>
    private RedirectToPageResult RedirectToNotes(Guid id) =>
        RedirectToPage("/Cases/Details", new { id, section = "notes", view = ReturnView });

    public Task<IActionResult> OnPostRecordManualChaseAsync(
        Guid id,
        long expectedVersion,
        string operationKey,
        string editLeaseToken,
        string channel,
        string recipient,
        string outcome,
        string? content,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandAsync(
            id,
            editLeaseToken,
            "record_manual_chase",
            // The attempt time is the server's: a chase is recorded as it is
            // asserted, never at a time the form carried (PR 670 port).
            actor => recordManualCaseChase.ExecuteAsync(
                new(
                    id,
                    expectedVersion,
                    editLeaseToken,
                    actor,
                    operationKey,
                    channel,
                    recipient,
                    timeProvider.GetUtcNow(),
                    outcome,
                    content),
                cancellationToken),
            "The manual chase was recorded and the next chase date was scheduled.",
            RedirectToChase);

    /// <summary>A chase is an entry of the History tab, so that is where it is read back.</summary>
    private RedirectToPageResult RedirectToChase(Guid id) =>
        RedirectToPage(
            "/Cases/Details",
            pageHandler: null,
            routeValues: new { id, section = "notes", view = ReturnView },
            fragment: Pegasus.Web.Presentation.CaseWorkspaceLabels.Chase.ReadBackFragment);

    /// <summary>
    /// Mark report sent and Unlink are Actions-menu items: in and out of an
    /// edit session, under the session's lease or one claimed for the action
    /// (operator, 29 September 2026).
    /// </summary>
    public Task<IActionResult> OnPostLinkReportEvidenceAsync(
        Guid id,
        Guid evidenceId,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        string? view,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "link_report_evidence",
            (actor, lease) => linkReportEvidence.ExecuteAsync(
                new(
                    id,
                    expectedVersion,
                    actor,
                    operationKey,
                    reason,
                    lease,
                    evidenceId,
                    // The primary view marks the primary work's report sent on
                    // its own work once the Audit exists (operator, 1 October 2026).
                    DetailsModel.WorkOf(view)),
                cancellationToken),
            "The exact retained report-Sent evidence was linked.",
            // ...and reads the outcome back where it was marked.
            DetailsModel.ViewRouteOf(view) is { } primaryView
                ? caseId => RedirectToPrimaryReport(caseId, primaryView)
                : null);

    public Task<IActionResult> OnPostMarkReportSentAsync(
        Guid id,
        Guid generationId,
        string channel,
        Guid? mailboxId,
        Guid? evidenceId,
        long expectedVersion,
        string operationKey,
        string? editLeaseToken,
        string? view,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "mark_report_sent",
            async (actor, lease) =>
            {
                var parsedChannel = channel?.Trim() switch
                {
                    "E-mail" or "Email" => ReportSendChannel.Email,
                    "WhatsApp" => ReportSendChannel.WhatsApp,
                    _ => throw new InvalidOperationException("Choose E-mail or WhatsApp.")
                };
                var result = await markReportSent.ExecuteAsync(
                    new(
                        id,
                        expectedVersion,
                        actor,
                        operationKey,
                        string.Empty,
                        lease,
                        DetailsModel.WorkOf(view),
                        generationId,
                        parsedChannel,
                        mailboxId,
                        evidenceId),
                    cancellationToken);
                if (result.DeclarationId == Guid.Empty)
                {
                    return "The exact retained report-Sent evidence was linked.";
                }
                if (result.Channel == ReportSendChannel.WhatsApp)
                {
                    return "Report marked sent by WhatsApp.";
                }
                return $"Report marked sent from {result.MailboxAddress}.";
            },
            MarkReportSentFailure,
            DetailsModel.ViewRouteOf(view) is { } primaryView
                ? caseId => RedirectToPrimaryReport(caseId, primaryView)
                : null);

    /// <summary>The primary view's Report section, where Mark report sent posted from it is read back.</summary>
    private RedirectToPageResult RedirectToPrimaryReport(Guid id, string view) =>
        RedirectToPage("/Cases/Details", new { id, section = "report", view });

    /// <summary>The approved refusals of Mark report sent, stated as Core and the store word them.</summary>
    private static readonly string[] MarkReportSentRefusals =
    [
        "Mark report sent is available only With Engineer.",
        "Report preparation requires an assigned Engineer.",
        "Generate and confirm the report before marking it sent.",
        "Choose E-mail or WhatsApp.",
        "A From mailbox is required.",
        "Choose the detected e-mail.",
        "That e-mail is no longer available for this report.",
        "This report is already marked sent."
    ];

    /// <summary>The approved refusal of Remove report sent mark.</summary>
    private static readonly string[] RemoveReportSentMarkRefusals =
    [
        "This report has no active mark to remove."
    ];

    private static string MarkReportSentFailure(Exception exception) =>
        ApprovedRefusal(exception, MarkReportSentRefusals);

    public Task<IActionResult> OnPostUnlinkReportEvidenceAsync(
        Guid id,
        Guid evidenceId,
        Guid? declarationId,
        long expectedVersion,
        string operationKey,
        string reason,
        string? editLeaseToken,
        string? view,
        CancellationToken cancellationToken) =>
        ExecuteCaseCommandUnderLeaseAsync(
            id,
            expectedVersion,
            editLeaseToken,
            "unlink_report_evidence",
            async (actor, lease) =>
            {
                await unlinkReportEvidence.ExecuteAsync(
                    new(
                        id,
                        expectedVersion,
                        actor,
                        operationKey,
                        reason,
                        lease,
                        evidenceId,
                        declarationId,
                        declarationId is null ? CaseWorkSelector.Current : DetailsModel.WorkOf(view)),
                    cancellationToken);
                return declarationId is null
                    ? "The report-Sent evidence was unlinked; retained evidence and history were preserved."
                    : "Report sent mark removed.";
            },
            exception => declarationId is null
                ? CaseCommandRefused
                : ApprovedRefusal(exception, RemoveReportSentMarkRefusals));
}
