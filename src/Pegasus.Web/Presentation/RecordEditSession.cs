using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Pages;

namespace Pegasus.Web.Presentation;

/// <summary>
/// The edit session of a record other than a Case (a Triage Case, a Vehicle images record, an
/// Unidentified item) as its page runs it: Edit, Cancel, the heartbeat, the leaving release, Ask to
/// edit, its answer and the long poll, all over the record's edit scope, and all as the Case page
/// runs its lease. Each page's handlers call it; the page decides only when its record takes a
/// change and which of its controls need the session.
/// </summary>
public sealed class RecordEditSession(
    IEditScopeLeases scopes,
    IEditScopeRequests requests,
    EditScopeRequestWatch watch,
    IDescribeCaseEditAuthorityHolder describeHolder,
    IHostApplicationLifetime hostLifetime,
    TimeProvider clock)
{
    /// <summary>What a save says when its session lapsed before it arrived.</summary>
    public const string Expired = "Editing expired before this change was saved. Reload and try again.";

    /// <summary>What a save, or Edit, says when the record moved on underneath it.</summary>
    public static string Changed(EditScopeKind kind) =>
        $"This {RecordName(kind)} changed while you were working. Reload and try again.";

    /// <summary>
    /// Who is editing the record, unnamed: a one-off change from another page is refused with it.
    /// </summary>
    public static string HeldBySomeone(EditScopeKind kind) =>
        $"Another member of staff is editing this {RecordName(kind)}. Reload to try again.";

    /// <summary>The record as the operator reading an ownership sentence names it.</summary>
    public static string RecordName(EditScopeKind kind) => kind switch
    {
        EditScopeKind.Triage => "Triage record",
        EditScopeKind.ImageIntake => "Vehicle images record",
        EditScopeKind.Unidentified => "Unidentified item",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// The scope and its request as the record's page draws them. The viewer's own live scope is
    /// theirs in every window, so a page that opens the record resumes it, as a Case page does.
    /// </summary>
    public Task<EditScopeRequestView> ReadAsync(
        EditScopeKind kind, Guid recordId, ActionActor actor, CancellationToken cancellationToken) =>
        requests.ReadRequestAsync(kind, recordId, actor, cancellationToken);

    /// <summary>
    /// The one place a page's edit controls are decided, as a Case page decides its own: only a
    /// request addressed to the live holder stands.
    /// </summary>
    public async Task<RecordEditState> DescribeAsync(
        EditScopeKind kind,
        Guid recordId,
        long version,
        EditScopeRequestView view,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(actor);
        var now = clock.GetUtcNow();
        var holderKind = view.HolderKind;
        var isEditing = view.OwnLease is not null;
        var colleagueIsEditing = view.HolderIsLive && !EditScopeAuthority.IsHolder(holderKind, view.Holder, actor);
        var request = view.Request is { } retained
            && CaseEditAuthority.RequestStands(retained, holderKind, view.Holder, view.ExpiresAtUtc, now)
                ? retained
                : null;
        var requestIsPending = request is not null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now);
        var viewerRequest = request is not null && CaseEditAuthority.IsRequester(request, actor) ? request : null;
        var requestToAnswer = isEditing && requestIsPending ? request : null;
        return new RecordEditState
        {
            Kind = kind,
            RecordId = recordId,
            Version = version,
            Lease = view.OwnLease,
            ColleagueIsEditing = colleagueIsEditing,
            Holder = colleagueIsEditing && view.Holder is { } holder
                ? await describeHolder.ExecuteAsync(holderKind, holder, actor, cancellationToken)
                : null,
            CanTakeOver = colleagueIsEditing
                && CaseEditAuthority.CanTakeOver(holderKind, view.Holder, view.ExpiresAtUtc, actor, request, now),
            ViewerRequest = viewerRequest,
            ViewerRequestIsPending = viewerRequest is not null && requestIsPending,
            ViewerMayAsk = colleagueIsEditing
                && CaseEditAuthority.CanRequest(holderKind, view.Holder, view.ExpiresAtUtc, actor, now)
                && viewerRequest is not { Answer: null }
                && !(viewerRequest is null && requestIsPending),
            RequestToAnswer = requestToAnswer,
            Requester = requestToAnswer is { RequesterKind: { } requesterKind }
                ? await describeHolder.ExecuteAsync(requesterKind, requestToAnswer.Requester, actor, cancellationToken)
                : null
        };
    }

    /// <summary>
    /// Edit, and Take over: claims the record's scope for the page. The viewer's own live scope,
    /// claimed from another window since this page was drawn, is resumed. A refusal throws.
    /// </summary>
    public async Task<EditScopeLease> ClaimAsync(
        EditScopeKind kind,
        Guid recordId,
        long expectedVersion,
        bool takeOver,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        try
        {
            return await scopes.ClaimAsync(
                new(kind, recordId, expectedVersion, actor, $"record-edit:{Guid.NewGuid():N}") { TakeOver = takeOver },
                cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            if ((await ReadAsync(kind, recordId, actor, cancellationToken)).OwnLease is { } own)
            {
                return own;
            }
            throw;
        }
    }

    /// <summary>
    /// A one-off change to received material from another page, refused while a colleague edits the
    /// record it stands on (<see cref="IEditScopeLeases.RequireMaterialFreeAsync"/>).
    /// </summary>
    public Task RequireMaterialFreeAsync(Guid receiptId, ActionActor actor, CancellationToken cancellationToken) =>
        scopes.RequireMaterialFreeAsync([receiptId], actor, cancellationToken);

    /// <summary>
    /// Proves the page's session before a change made of several commands, and renews it: the
    /// change is refused without the held scope, exactly as a single save's is in its store.
    /// </summary>
    public Task RequireAsync(
        EditScopeKind kind, Guid recordId, string? token, ActionActor actor, CancellationToken cancellationToken) =>
        string.IsNullOrWhiteSpace(token)
            ? throw new EditScopeExpiredException(kind, recordId)
            : scopes.HeartbeatAsync(new(kind, recordId, actor, token), cancellationToken);

    /// <summary>
    /// Cancel, and the release a leaving page beacons: a scope already gone, or already claimed by
    /// somebody else, is what both ask for.
    /// </summary>
    public async Task ReleaseAsync(
        EditScopeKind kind, Guid recordId, string? token, ActionActor actor, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        try
        {
            await scopes.ReleaseAsync(
                new(kind, recordId, actor, $"record-edit-release:{Guid.NewGuid():N}", token), cancellationToken);
        }
        catch (Exception exception) when (exception is EditScopeExpiredException or EditScopeConflictException)
        {
            // Nothing left to give back.
        }
    }

    public async Task<IActionResult> HeartbeatAsync(
        EditScopeKind kind, Guid recordId, string? token, ActionActor actor, CancellationToken cancellationToken)
    {
        try
        {
            await RequireAsync(kind, recordId, token, actor, cancellationToken);
            return new OkResult();
        }
        catch (Exception exception) when (exception is EditScopeExpiredException or EditScopeConflictException)
        {
            // Expired, or handed to the colleague who asked: either way this page no longer holds it.
            return new ConflictObjectResult(
                $"Editing this {RecordName(kind)} has ended. Reload it before making further changes.");
        }
    }

    /// <summary>
    /// What a refused edit, save or one-off change says about the record's scope; null when the
    /// refusal is not this record's scope's (a destination's, or another rule's).
    /// </summary>
    public async Task<string?> RefusalAsync(
        EditScopeKind kind, Guid recordId, ActionActor actor, Exception refusal, CancellationToken cancellationToken) =>
        refusal switch
        {
            EditScopeConflictException held when held.ScopeKind == kind => await HeldMessageAsync(kind, recordId, actor, cancellationToken),
            EditScopeExpiredException expired when expired.ScopeKind == kind => Expired,
            EditScopeVersionConflictException moved when moved.ScopeKind == kind => Changed(kind),
            _ => null
        };

    /// <summary>Who is editing the record. One wording for every surface a change to it is refused on.</summary>
    public async Task<string> HeldMessageAsync(
        EditScopeKind kind, Guid recordId, ActionActor actor, CancellationToken cancellationToken)
    {
        var active = await scopes.GetActiveAsync(kind, recordId, actor, cancellationToken);
        if (active is null)
        {
            return HeldBySomeone(kind);
        }

        var isSelf = EditScopeAuthority.IsHolder(active.HolderKind, active.Holder, actor);
        var holder = isSelf
            ? CaseEditAuthorityHolder.Unnamed
            : await describeHolder.ExecuteAsync(active.HolderKind, active.Holder, actor, cancellationToken);
        return EditModeDisplay.HeldBy(RecordName(kind), holder, isSelf);
    }

    /// <summary>
    /// Asks the member of staff holding the scope to hand it over, answering the state the page's
    /// script reads; null when the record is not found. The page the requester redraws reads the
    /// request from the record itself, so nothing is kept in TempData.
    /// </summary>
    public async Task<string?> AskAsync(
        EditScopeKind kind,
        Guid recordId,
        long expectedVersion,
        string? operationKey,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        try
        {
            var raised = await requests.RaiseRequestAsync(
                new(kind, recordId, expectedVersion, actor,
                    string.IsNullOrWhiteSpace(operationKey) ? StaffPageModel.NewOperationKey() : operationKey.Trim()),
                cancellationToken);
            return raised.Outcome switch
            {
                CaseEditRequestOutcome.Pending => "pending",
                CaseEditRequestOutcome.Free => "free",
                CaseEditRequestOutcome.Held => "held",
                CaseEditRequestOutcome.AutomationHeld => "automation-held",
                CaseEditRequestOutcome.Accepted => "accepted",
                _ => throw new InvalidDataException($"An unknown request outcome '{raised.Outcome}' was answered.")
            };
        }
        catch (EditScopeRequestRefusedException exception)
        {
            return exception.Refusal == CaseEditRequestRefusal.AlreadyAsked ? "already-asked" : "declined";
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not StaffAuthorizationException)
        {
            return "refused";
        }
    }

    /// <summary>
    /// The holder's Accept or Deny, or the requester's withdrawal. Accept hands the scope over; a
    /// withdrawal is beacon-safe and answers 204 whatever it found. Null asks the page to redraw.
    /// </summary>
    public async Task<IActionResult?> AnswerAsync(
        EditScopeKind kind,
        Guid recordId,
        Guid requestId,
        string? answer,
        string? token,
        bool isScriptRequest,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var parsed = answer?.Trim().ToLowerInvariant() switch
        {
            "accept" => CaseEditRequestAnswer.Accepted,
            "decline" => CaseEditRequestAnswer.Declined,
            "withdraw" => CaseEditRequestAnswer.Withdrawn,
            _ => (CaseEditRequestAnswer?)null
        };
        if (parsed is not { } parsedAnswer || recordId == Guid.Empty || requestId == Guid.Empty)
        {
            return new BadRequestResult();
        }

        try
        {
            await requests.AnswerRequestAsync(
                new(kind, recordId, actor, requestId, parsedAnswer, token), cancellationToken);
        }
        catch (KeyNotFoundException)
        {
            return new NotFoundResult();
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not StaffAuthorizationException)
        {
            return parsedAnswer == CaseEditRequestAnswer.Withdrawn
                ? new NoContentResult()
                : isScriptRequest ? new StatusCodeResult(StatusCodes.Status409Conflict) : null;
        }

        return isScriptRequest || parsedAnswer == CaseEditRequestAnswer.Withdrawn ? new NoContentResult() : null;
    }

    /// <summary>
    /// The long poll: answers at once when the record's scope or request differs from the stamp
    /// the page last saw, otherwise holds on the record's signal for up to
    /// <see cref="CaseEditRequestWatch.MaximumHold"/> and answers the record as it stands. A page
    /// that has gone gets nothing; a host that is stopping answers at once.
    /// </summary>
    public async Task<IActionResult> WatchAsync(
        EditScopeKind kind, Guid recordId, string? stamp, ActionActor actor, CancellationToken cancellationToken)
    {
        if (recordId == Guid.Empty)
        {
            return new BadRequestResult();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, hostLifetime.ApplicationStopping);
        EditScopeRequestView view;
        try
        {
            view = await watch.WaitAsync(
                kind,
                recordId,
                actor,
                string.IsNullOrWhiteSpace(stamp) ? null : stamp,
                CaseEditRequestWatch.MaximumHold,
                linked.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (OperationCanceledException)
        {
            view = await watch.WaitAsync(kind, recordId, actor, null, TimeSpan.Zero, CancellationToken.None);
        }
        catch (KeyNotFoundException)
        {
            return new NotFoundResult();
        }

        object? holder = null;
        if (view.HolderIsLive && view.Holder is { } holderSubject)
        {
            var isViewer = EditScopeAuthority.IsHolder(view.HolderKind, holderSubject, actor);
            var named = isViewer
                ? null
                : await describeHolder.ExecuteAsync(view.HolderKind, holderSubject, actor, cancellationToken);
            holder = new
            {
                name = named is null ? null : EditModeDisplay.HolderName(named),
                isAi = view.HolderKind == ActorKind.Automation,
                isViewer
            };
        }

        object? request = null;
        if (view.Request is { } standing)
        {
            var isViewer = CaseEditAuthority.IsRequester(standing, actor);
            var named = isViewer
                ? null
                : await describeHolder.ExecuteAsync(standing.RequesterKind, standing.Requester, actor, cancellationToken);
            request = new
            {
                id = standing.Id,
                requester = named is null ? null : EditModeDisplay.HolderName(named),
                isAi = standing.RequesterKind == ActorKind.Automation,
                isViewer,
                state = standing.Answer switch
                {
                    CaseEditRequestAnswer.Accepted => "accepted",
                    CaseEditRequestAnswer.Declined => "declined",
                    CaseEditRequestAnswer.Withdrawn => "withdrawn",
                    _ => view.RequestIsPending ? "pending" : "unanswered"
                },
                answerBy = standing.RequestedAtUtc + CaseEditAuthority.RequestAnswerWindow
            };
        }

        return new JsonResult(new { stamp = view.Stamp, version = view.Version, holder, request });
    }
}

/// <summary>
/// A record's edit controls as its page draws them (<see cref="RecordEditSession.DescribeAsync"/>):
/// the edit bar, the ribbon's "is editing" chip and the Accept or Deny dialogue read it and decide
/// nothing themselves.
/// </summary>
public sealed record RecordEditState
{
    public required EditScopeKind Kind { get; init; }

    public required Guid RecordId { get; init; }

    public required long Version { get; init; }

    /// <summary>The viewer's own live scope: the page is in edit mode.</summary>
    public EditScopeLease? Lease { get; init; }

    public bool IsEditing => Lease is not null;

    /// <summary>The token every save the page draws presents; empty while it is read only.</summary>
    public string Token => Lease?.Token ?? string.Empty;

    /// <summary>Someone other than the viewer holds the record's live edit scope.</summary>
    public bool ColleagueIsEditing { get; init; }

    /// <summary>The colleague who holds the scope, named by account (the Automation Actor as itself).</summary>
    public CaseEditAuthorityHolder? Holder { get; init; }

    /// <summary>
    /// The viewer may take the colleague's live scope: at once when the Automation Actor holds it,
    /// and when a member of staff does, only after the viewer asked and was not answered.
    /// </summary>
    public bool CanTakeOver { get; init; }

    /// <summary>
    /// The viewer's own request to edit standing against the colleague's scope, whatever its
    /// answer: pending draws the waiting line, unanswered offers Take over anyway, declined says
    /// so and offers Ask to edit again.
    /// </summary>
    public CaseEditRequestSnapshot? ViewerRequest { get; init; }

    /// <summary>The viewer's own request is still inside its answer window.</summary>
    public bool ViewerRequestIsPending { get; init; }

    /// <summary>
    /// Ask to edit is offered: a member of staff holds the scope, the viewer is not asking
    /// already, and nobody else's request is still being answered.
    /// </summary>
    public bool ViewerMayAsk { get; init; }

    /// <summary>The request addressed to the viewer, who holds the scope, still inside its answer window.</summary>
    public CaseEditRequestSnapshot? RequestToAnswer { get; init; }

    public CaseEditAuthorityHolder? Requester { get; init; }

    /// <summary>The long poll runs while the viewer holds the scope or has asked for it.</summary>
    public bool Watches => IsEditing || ViewerRequest is not null;

    /// <summary>What the page drew of the viewer's request, for the long poll to compare with.</summary>
    public string DrawnRequest => ViewerRequest switch
    {
        null => string.Empty,
        { Answer: CaseEditRequestAnswer.Accepted } => "accepted",
        { Answer: CaseEditRequestAnswer.Declined } => "declined",
        { Answer: CaseEditRequestAnswer.Withdrawn } => "withdrawn",
        _ => ViewerRequestIsPending ? "pending" : "unanswered"
    };

    public string RecordName => RecordEditSession.RecordName(Kind);

    /// <summary>
    /// The page handler's name: a Triage Case shares its page with the Case record, whose handlers
    /// carry the plain names.
    /// </summary>
    public string Handler(string name) => Kind == EditScopeKind.Triage ? "Triage" + name : name;

    /// <summary>The Edit button's word: Vehicle images keeps the one it has.</summary>
    public string EditLabel => Kind == EditScopeKind.ImageIntake ? "Edit record" : CaseWorkspaceLabels.Frame.Edit;
}
