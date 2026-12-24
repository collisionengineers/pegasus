using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Web.Pages.Cases;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages;

/// <summary>The page tabs, edit session, note command and timeline shared by Vehicle images and Unidentified.</summary>
public abstract partial class IntakeRecordPageModel(
    IIntakeRecordTimelineStore timeline,
    GetIntakeRecordCorrespondence correspondence,
    ILogger<IntakeRecordPageModel> logger,
    IStaffAccountQueries staffAccounts,
    RecordEditSession editSession) : StaffPageModel
{
    [BindProperty(SupportsGet = true)]
    public int NotesPage { get; set; }

    [BindProperty(SupportsGet = true)]
    public int HistoryPage { get; set; }

    public Dictionary<string, string?> RefreshFields => new()
    {
        ["notesPage"] = NotesPage > 1 ? NotesPage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        ["historyPage"] = HistoryPage > 1 ? HistoryPage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null
    };

    public IntakeRecordTimeline Timeline { get; private set; } = null!;
    public abstract bool IsOpen { get; }
    public abstract Guid RecordId { get; }
    public abstract string RecordReference { get; }
    public abstract int FileCount { get; }
    public CaseCorrespondenceEmail? Mail { get; protected set; }
    public int? CorrespondenceCount => Mail is not null ? 1 : CorrespondenceFailed ? null : Source?.MessageCount ?? 0;
    public bool CorrespondenceFailed => ChatFailed || MailFailed;
    public bool ChatFailed { get; protected set; }
    protected bool MailFailed { get; set; }
    public abstract bool WhatsAppConfigured { get; }
    public ImageIntakeSource? Source { get; protected set; }
    public string? NoteDraft { get; private set; }
    public string? NoteError { get; private set; }

    /// <summary>
    /// The record's edit controls: it opens read only, and the changes that need its scope are
    /// drawn while the viewer holds it. Null once the record takes no change.
    /// </summary>
    public RecordEditState? Editing { get; private set; }

    public bool IsEditing => Editing?.IsEditing == true;

    /// <summary>The token every save the page draws presents.</summary>
    public string EditLeaseToken => Editing?.Token ?? string.Empty;

    protected RecordEditSession EditSession { get; } = editSession;

    protected abstract EditScopeKind EditKind { get; }

    /// <summary>The version the record's edit controls present.</summary>
    protected abstract long EditVersion { get; }

    protected abstract IntakeRecord Owner(Guid id);
    public abstract Task<IActionResult> OnGetAsync(Guid id, CancellationToken cancellationToken);

    protected async Task<(CaseCorrespondenceEmail? Mail, bool Failed)> ReadMailAsync(
        ActionActor actor, Guid id, CancellationToken token)
    {
        try
        {
            return (await correspondence.ReadMailAsync(actor, Owner(id), token), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not StaffAuthorizationException)
        {
            LogFailed(logger, id, exception);
            return (null, true);
        }
    }

    /// <summary>Starts the edit scope's read beside the page's others; null when the record offers no edit.</summary>
    private protected Task<EditScopeRequestView>? StartEditRead(BoundedReads reads, Guid id, ActionActor? actor) =>
        IsOpen && actor is not null && StaffAuthorization.IsAuthorized(actor, StaffAccessRight.PerformCasework)
            ? reads.Start(token => EditSession.ReadAsync(EditKind, id, actor, token))
            : null;

    private protected async Task ApplyEditReadAsync(
        Task<EditScopeRequestView>? read, Guid id, ActionActor? actor, CancellationToken token) =>
        Editing = read is null
            ? null
            : await EditSession.DescribeAsync(EditKind, id, EditVersion, await read, actor!, token);

    /// <summary>Edit, and Take over: the page then draws the record in edit mode, or why it was refused.</summary>
    public async Task<IActionResult> OnPostEditAsync(
        Guid id, long expectedVersion, bool takeOver, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        EditScopeLease? claimed = null;
        try
        {
            claimed = await EditSession.ClaimAsync(EditKind, id, expectedVersion, takeOver, actor, cancellationToken);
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
                await EditSession.RefusalAsync(EditKind, id, actor, exception, cancellationToken) ?? exception.Message);
        }

        var page = await OnGetAsync(id, cancellationToken);
        if (claimed is not null && Editing is null)
        {
            // The record stopped taking changes as Edit was pressed.
            await EditSession.ReleaseAsync(EditKind, id, claimed.Token, actor, CancellationToken.None);
        }
        return page;
    }

    public async Task<IActionResult> OnPostCancelEditAsync(
        Guid id, string? editLeaseToken, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        await EditSession.ReleaseAsync(EditKind, id, editLeaseToken, actor, cancellationToken);
        return RedirectToPage(new { id });
    }

    /// <summary>The release a leaving page beacons: 204 whether or not a scope was still there.</summary>
    public async Task<IActionResult> OnPostReleaseScopeBeaconAsync(
        Guid id, string? editLeaseToken, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        await EditSession.ReleaseAsync(EditKind, id, editLeaseToken, actor, cancellationToken);
        return new NoContentResult();
    }

    public async Task<IActionResult> OnPostHeartbeatEditAsync(
        Guid id, string? editLeaseToken, CancellationToken cancellationToken) =>
        TryGetActor(out var actor)
            ? await EditSession.HeartbeatAsync(EditKind, id, editLeaseToken, actor, cancellationToken)
            : Forbid();

    /// <summary>Ask to edit: a script post answers the state as JSON; a plain post redraws the page.</summary>
    public async Task<IActionResult> OnPostRequestEditAsync(
        Guid id, long expectedVersion, string? operationKey, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var state = await EditSession.AskAsync(
                EditKind, id, expectedVersion, operationKey, actor, cancellationToken);
            return state is null
                ? NotFound()
                : IsScriptRequest ? new JsonResult(new { state }) : RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    public async Task<IActionResult> OnPostAnswerEditRequestAsync(
        Guid id, Guid requestId, string? answer, string? editLeaseToken, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            return await EditSession.AnswerAsync(
                EditKind, id, requestId, answer, editLeaseToken, IsScriptRequest, actor, cancellationToken)
                ?? RedirectToPage(new { id });
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    public async Task<IActionResult> OnPostWatchEditRequestAsync(
        Guid id, string? stamp, CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            return await EditSession.WatchAsync(EditKind, id, stamp, actor, cancellationToken);
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Correspondence read failed for record {RecordId}.")]
    private static partial void LogFailed(ILogger logger, Guid recordId, Exception exception);

    protected async Task<(ImageIntakeSource? Source, bool Failed)> ReadSourceAsync(
        IImageIntakeSourceReads sourceReads, Guid id, IReadOnlyCollection<string> tokens, CancellationToken token)
    {
        try
        {
            var source = await sourceReads.ReadAsync(tokens, token,
                includeRegistrationMessages: Owner(id).UnidentifiedItemId.HasValue, includeMessageCount: true);
            return (source, source is null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not StaffAuthorizationException)
        {
            LogFailed(logger, id, exception);
            return (null, true);
        }
    }

    public async Task<IActionResult> OnGetWhatsAppTabAsync(
        Guid id,
        DateTimeOffset? beforeUtc,
        Guid? beforeId,
        [FromServices] ReadCaseWhatsApp messages,
        CancellationToken cancellationToken)
    {
        if (!WhatsAppConfigured || id == Guid.Empty)
        {
            return NotFound();
        }
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        const int take = Cases.DetailsModel.DefaultCaseWhatsAppTake;
        var page = new WhatsAppPage(beforeUtc, beforeId, take + 1).Normalized();
        var chat = await correspondence.ReadChatAsync(actor, Owner(id), page, cancellationToken);
        if (chat is null)
        {
            return NotFound();
        }

        var shown = chat.Messages.Take(take).Reverse().ToArray();
        var details = await messages.DetailsAsync(actor, shown, cancellationToken);
        return Partial("Shared/_IntakeWhatsApp", new IntakeWhatsAppView(
            id, new WhatsAppFeedView(shown, details, null, chat.MergedIntoCaseId),
            chat.Messages.Count > take, page.BeforeUtc.HasValue));
    }

    public async Task<IActionResult> OnPostAddNoteAsync(
        Guid id,
        string? note,
        string operationKey,
        [FromServices] AddIntakeRecordNote addNote,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (id == Guid.Empty)
        {
            return NotFound();
        }

        try
        {
            await addNote.ExecuteAsync(new(Owner(id), actor, operationKey, note ?? string.Empty), cancellationToken);
            TempData["Confirmation"] = OperatorLabels.Triage.NoteAdded;
            return RedirectToPage(null, null,
                new { id, historyPage = HistoryPage > 1 ? HistoryPage : (int?)null }, "record-notes");
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            NoteDraft = note;
            NoteError = OperatorLabels.ActionNotApplied;
            return await OnGetAsync(id, cancellationToken);
        }
    }

    protected Task<CaseTimelinePage> ReadNotesAsync(Guid id, CancellationToken token) =>
        timeline.ListNotesAsync(Owner(id), NotesPage, token);

    protected Task<IntakeRecordHistory> ReadHistoryAsync(
        Guid id,
        IReadOnlyList<ImageVrmSuggestion> readings,
        CancellationToken token) =>
        timeline.ListHistoryAsync(Owner(id), readings, HistoryPage, token);

    // Names depend only on these two pages. Start that single lookup as
    // soon as both finish, while unrelated reads are still in flight.
    private protected async Task FinishReadsAsync(
        BoundedReads reads, Task<CaseTimelinePage> notes, Task<IntakeRecordHistory> history)
    {
        var notePage = await notes;
        var historyPage = await history;
        var authors = reads.Start(token => IntakeRecordTimeline.ReadAuthorsAsync(
            notePage, historyPage, staffAccounts, token));
        await reads.WhenAllAsync();
        Timeline = await authors;
    }
}

public sealed record IntakeWhatsAppView(Guid Id, WhatsAppFeedView Feed, bool HasEarlier, bool IsEarlier);

public sealed record WhatsAppFeedView(
    IReadOnlyList<WhatsAppMessageRow> Messages,
    WhatsAppPageDetails Details,
    CaseWhatsAppTabView? Case,
    Guid? MergedIntoCaseId);
