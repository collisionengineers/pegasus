using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Case alerts. Like a Case note, an alert act takes no edit lease and no
/// expected version, and its history event leaves the Case's version alone.
/// The Case's workflow row is locked for the act, so two people acting at once
/// are put in order and each act is recorded once.
/// </summary>
internal sealed class EfCaseAlertStore(IDbContextFactory<PegasusDbContext> contextFactory) : ICaseAlertStore
{
    public async Task<Guid> RaiseAsync(
        RaiseCaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        // The alert's identifier travels with its history entry as a JSON object, since the
        // timeline asks every entry's result for its guidance, so a repeat of the act answers
        // the alert it raised.
        var alertId = Guid.NewGuid();
        var entry = await CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, RaiseCaseAlert.EventType, request.Text),
            occurredAtUtc,
            (context, workflow) =>
            {
                RequireNoColleagueEditing(workflow, request.Actor, occurredAtUtc);
                context.CaseAlerts.Add(new()
                {
                    Id = alertId,
                    CaseId = request.CaseId,
                    Text = request.Text,
                    RaisedByActorKind = request.Actor.Kind.ToString(),
                    RaisedByActorSubjectId = CaseActivityActor.Of(request.Actor).SubjectId,
                    RaisedAtUtc = occurredAtUtc
                });
                return Task.FromResult<string?>(request.Text);
            },
            cancellationToken,
            JsonSerializer.Serialize(new { alertId })) ?? throw new InvalidDataException("A raised alert records a history entry.");
        if (entry.ResultJson is not { } recorded)
        {
            throw new InvalidDataException("A raised alert's history entry names no alert.");
        }

        using var result = JsonDocument.Parse(recorded);
        return result.RootElement.GetProperty("alertId").GetGuid();
    }

    public Task AcknowledgeAsync(
        CaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, AcknowledgeCaseAlert.EventType, request.AlertId.ToString("N")),
            occurredAtUtc,
            async (context, _) =>
            {
                var alert = await LoadAsync(context, request, cancellationToken);
                // An acknowledgement is the actor's own, by kind and exact subject.
                var by = CaseActivityActor.Of(request.Actor);
                var kind = by.Kind.ToString();
                // A colleague may have cancelled it while the pop-up was open:
                // there is then nothing left to acknowledge.
                if (alert.CancelledAtUtc is not null
                    || await context.CaseAlertAcknowledgements.AnyAsync(
                        item => item.AlertId == alert.Id && item.ActorKind == kind && item.ActorSubjectId == by.SubjectId,
                        cancellationToken))
                {
                    return null;
                }

                context.CaseAlertAcknowledgements.Add(new()
                {
                    AlertId = alert.Id,
                    ActorKind = kind,
                    ActorSubjectId = by.SubjectId,
                    AcknowledgedAtUtc = occurredAtUtc
                });
                return alert.Text;
            },
            cancellationToken);

    public Task CancelAsync(
        CaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, CancelCaseAlert.EventType, request.AlertId.ToString("N")),
            occurredAtUtc,
            async (context, workflow) =>
            {
                RequireNoColleagueEditing(workflow, request.Actor, occurredAtUtc);
                var alert = await LoadAsync(context, request, cancellationToken);
                if (alert.CancelledAtUtc is not null)
                {
                    return null;
                }

                alert.CancelledByActorKind = request.Actor.Kind.ToString();
                alert.CancelledByActorSubjectId = CaseActivityActor.Of(request.Actor).SubjectId;
                alert.CancelledAtUtc = occurredAtUtc;
                return alert.Text;
            },
            cancellationToken);

    public async Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var alerts = await context.CaseAlerts
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .OrderByDescending(item => item.RaisedAtUtc)
            .ThenByDescending(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var alertIds = alerts.Select(item => item.Id).ToArray();
        var acknowledgements = alerts.Length == 0
            ? []
            : await context.CaseAlertAcknowledgements
                .AsNoTracking()
                .Where(item => alertIds.Contains(item.AlertId))
                .ToArrayAsync(cancellationToken);
        // The staff who can open Cases: an enabled account holding a role.
        var enabledStaff = (await context.Users
            .AsNoTracking()
            .Where(user => user.IsEnabled && context.UserRoles.Any(role => role.UserId == user.Id))
            .Select(user => user.Id)
            .ToArrayAsync(cancellationToken)).ToHashSet();
        var byAlert = acknowledgements.ToLookup(item => item.AlertId, item => ActorOf(item.ActorKind, item.ActorSubjectId));
        return new(
            [.. alerts.Select(item => new CaseAlertListing(
                Map(item, [.. byAlert[item.Id]]),
                // The count is of enabled staff: the kind is checked, so a client whose id is
                // shaped like a staff id is not counted as that person.
                byAlert[item.Id].Count(by => by.StaffId is { } staffId && enabledStaff.Contains(staffId)),
                item is { CancelledByActorKind: { } cancelledKind, CancelledByActorSubjectId: { } cancelledSubject, CancelledAtUtc: { } cancelledAt }
                    ? new(ActorOf(cancelledKind, cancelledSubject), cancelledAt)
                    : null))],
            enabledStaff.Count);
    }

    /// <summary>
    /// The active alerts and pinned notes the Case page draws, in one command,
    /// on the frame's own context. A closed or archived Case shows no alert. The
    /// pinned notes' words are a second command, sent only when one is pinned.
    /// </summary>
    internal static async Task<(IReadOnlyList<CaseAlert> Alerts, IReadOnlyList<CasePinnedNote> PinnedNotes)>
        ReadForPageAsync(
            PegasusDbContext context,
            CaseWorkflowEntity workflow,
            CancellationToken cancellationToken)
    {
        var caseId = workflow.CaseId;
        var read = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => new
            {
                Alerts = context.CaseAlerts
                    .Where(alert => alert.CaseId == item.CaseId && alert.CancelledAtUtc == null)
                    .OrderBy(alert => alert.RaisedAtUtc)
                    .ThenBy(alert => alert.Id)
                    .Select(alert => new
                    {
                        alert.Id,
                        alert.Text,
                        alert.RaisedByActorKind,
                        alert.RaisedByActorSubjectId,
                        alert.RaisedAtUtc,
                        AcknowledgedBy = context.CaseAlertAcknowledgements
                            .Where(acknowledgement => acknowledgement.AlertId == alert.Id)
                            .Select(acknowledgement => new { acknowledgement.ActorKind, acknowledgement.ActorSubjectId })
                            .ToList()
                    })
                    .ToList(),
                Pins = context.CaseNotePins
                    .Where(pin => pin.CaseId == item.CaseId)
                    .OrderByDescending(pin => pin.PinnedAtUtc)
                    .ThenByDescending(pin => pin.NoteId)
                    .Select(pin => new { pin.NoteId })
                    .ToList()
            })
            .SingleAsync(cancellationToken);

        var open = workflow.ArchivedAtUtc is null
            && !CaseLifecycleRules.IsTerminal(Enum.Parse<CaseLifecycleState>(workflow.State));
        IReadOnlyList<CaseAlert> alerts = open
            ? [.. read.Alerts.Select(alert => new CaseAlert(
                alert.Id,
                alert.Text,
                ActorOf(alert.RaisedByActorKind, alert.RaisedByActorSubjectId),
                alert.RaisedAtUtc,
                [.. alert.AcknowledgedBy.Select(by => ActorOf(by.ActorKind, by.ActorSubjectId))]))]
            : [];
        if (read.Pins.Count == 0)
        {
            return (alerts, []);
        }

        var noteIds = read.Pins.Select(pin => pin.NoteId).ToArray();
        var notes = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => noteIds.Contains(item.Id))
            .Select(item => new { item.Id, item.Reason, item.ActorSubjectId, item.ActorKind, item.OccurredAtUtc })
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return (
            alerts,
            [.. read.Pins
                .Where(pin => notes.ContainsKey(pin.NoteId))
                .Select(pin => new CasePinnedNote(
                    pin.NoteId,
                    notes[pin.NoteId].Reason ?? string.Empty,
                    notes[pin.NoteId].ActorSubjectId,
                    notes[pin.NoteId].ActorKind,
                    notes[pin.NoteId].OccurredAtUtc))]);
    }

    private static CaseAlert Map(CaseAlertEntity item, IReadOnlyList<CaseActivityActor> acknowledgedBy) =>
        new(item.Id, item.Text, ActorOf(item.RaisedByActorKind, item.RaisedByActorSubjectId), item.RaisedAtUtc, acknowledgedBy);

    private static CaseActivityActor ActorOf(string kind, string subjectId) =>
        new(Enum.Parse<ActorKind>(kind), subjectId);

    private static async Task<CaseAlertEntity> LoadAsync(
        PegasusDbContext context,
        CaseAlertRequest request,
        CancellationToken cancellationToken) =>
        await context.CaseAlerts.SingleOrDefaultAsync(
            item => item.Id == request.AlertId && item.CaseId == request.CaseId, cancellationToken)
        ?? throw new KeyNotFoundException($"Case alert '{request.AlertId}' was not found.");

    internal static void RequireNoColleagueEditing(
        CaseWorkflowEntity workflow,
        ActionActor actor,
        DateTimeOffset nowUtc)
    {
        ActorKind? holderKind = Enum.TryParse<ActorKind>(workflow.EditLeaseHolderKind, out var parsed) ? parsed : null;
        if (CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, nowUtc)
            && !CaseEditAuthority.IsHolder(holderKind, workflow.EditLeaseHolder, actor))
        {
            throw new CaseEditLeaseConflictException(workflow.CaseId, workflow.Version);
        }
    }
}

internal sealed class EfCaseUrgencyStore(IDbContextFactory<PegasusDbContext> contextFactory) : ICaseUrgencyStore
{
    public async Task<IReadOnlySet<Guid>> FindUrgentAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken)
    {
        if (caseIds.Count == 0) { return new HashSet<Guid>(); }
        var ids = caseIds.ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var urgent = await context.CaseWorkflows.AsNoTracking()
            .Where(item => item.IsUrgent && EF.Parameter(ids).Contains(item.CaseId))
            .Select(item => item.CaseId)
            .ToArrayAsync(cancellationToken);
        return urgent.ToHashSet();
    }

    public Task SetAsync(SetCaseUrgencyRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey,
                request.IsUrgent ? SetCaseUrgency.MarkedEventType : SetCaseUrgency.ClearedEventType,
                string.Concat(request.IsUrgent ? "true:" : "false:", request.ExpectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)), AdvancesWorkflow: true),
            occurredAtUtc,
            (_, workflow) =>
            {
                EfCaseAlertStore.RequireNoColleagueEditing(workflow, request.Actor, occurredAtUtc);
                if (workflow.Version != request.ExpectedVersion)
                {
                    throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, workflow.Version);
                }
                if (workflow.IsUrgent == request.IsUrgent) { return Task.FromResult<string?>(null); }
                workflow.IsUrgent = request.IsUrgent;
                return Task.FromResult<string?>(request.IsUrgent ? SetCaseUrgency.MarkedHistory : SetCaseUrgency.ClearedHistory);
            },
            cancellationToken);
}

/// <summary>One alert or pin act: who, under which key, recorded as what, and what it was asked for.</summary>
internal sealed record CaseRecordAct(
    Guid CaseId,
    ActionActor Actor,
    string OperationKey,
    string EventType,
    string Content,
    bool AdvancesWorkflow = false);

/// <summary>
/// Records a Case act under the workflow lock. The operation key is the replay
/// boundary; acts that change the workflow advance its version.
/// </summary>
internal static class CaseRecordEvents
{
    /// <summary>
    /// Runs one act under the Case's lock, on a Case neither closed nor
    /// archived. <paramref name="act"/> answers the history entry's words, or
    /// null when there was nothing to do and nothing is recorded. Answers the
    /// entry a repeat of the act found, the one it wrote, or null when nothing
    /// was recorded; <paramref name="resultJson"/> is kept on a written entry
    /// for a later repeat to read back.
    /// </summary>
    public static async Task<CaseWorkflowEventEntity?> ActAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        CaseRecordAct request,
        DateTimeOffset occurredAtUtc,
        Func<PegasusDbContext, CaseWorkflowEntity, Task<string?>> act,
        CancellationToken cancellationToken,
        string? resultJson = null)
    {
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            request.CaseId,
            ActorKind = request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            request.OperationKey,
            request.EventType,
            request.Content
        }));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey)
            .SingleOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            if (!CaseOperationReplay.FixedTimeEquals(replay.RequestHash, requestHash))
            {
                throw new InvalidOperationException(
                    "This operation key is already associated with a different Case action.");
            }

            return replay;
        }

        var workflow = await CaseMutationGuard.RequireMutableAsync(context, request.CaseId, cancellationToken);
        var beforeVersion = workflow.Version;
        var words = await act(context, workflow);
        if (words is null)
        {
            return null;
        }

        if (request.AdvancesWorkflow)
        {
            CaseMutationGuard.Advance(workflow);
        }
        var entry = Entry(workflow, request.Actor, request.EventType, request.OperationKey, requestHash, words, occurredAtUtc);
        entry.BeforeVersion = beforeVersion;
        entry.ResultJson = resultJson;
        context.CaseWorkflowEvents.Add(entry);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return entry;
    }

    public static CaseWorkflowEventEntity Entry(
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string eventType,
        string operationKey,
        string requestHash,
        string words,
        DateTimeOffset occurredAtUtc) => new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = words,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = workflow.Version,
            AfterVersion = workflow.Version
        };
}
