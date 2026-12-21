using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>
/// Who raised, cancelled or acknowledged a Case alert, or pinned a note: the
/// actor kind and subject, as the Case's history keeps them. A member of staff
/// is a Staff actor whose subject is the account id in canonical form; the
/// Automation Actor is its client. The kind is part of the identity, so a
/// client whose id looks like a staff id is still not that person.
/// </summary>
public readonly record struct CaseActivityActor(ActorKind Kind, string SubjectId)
{
    public static CaseActivityActor Of(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return new(actor.Kind, Canonical(actor.Kind, actor.SubjectId));
    }

    public static CaseActivityActor Staff(Guid staffId) => new(ActorKind.Staff, staffId.ToString("D"));

    /// <summary>The staff account, for a Staff actor whose subject is one; otherwise null.</summary>
    public Guid? StaffId =>
        Kind == ActorKind.Staff && Guid.TryParse(SubjectId, out var id) && id != Guid.Empty ? id : null;

    internal static string Canonical(ActorKind kind, string subjectId) =>
        kind == ActorKind.Staff && Guid.TryParse(subjectId, out var id) ? id.ToString("D") : subjectId;
}

/// <summary>
/// A Case alert: words raised on a Case that each member of staff, the raiser
/// included, is shown until that person acknowledges them, or until anyone
/// cancels the alert. The Automation Actor raises, acknowledges and cancels
/// alerts too; its acknowledgement is its own and never stands for a person's.
/// </summary>
public sealed record CaseAlert(
    Guid AlertId,
    string Text,
    CaseActivityActor RaisedBy,
    DateTimeOffset RaisedAtUtc,
    IReadOnlyList<CaseActivityActor> AcknowledgedBy)
{
    public string RaisedByName { get; init; } = ActorDisplayNames.FormerStaff;
}

/// <summary>An alert as the Case alerts dialog lists it: <see cref="Cancellation"/> is null while it is active.</summary>
public sealed record CaseAlertListing(
    CaseAlert Alert,
    int AcknowledgedByEnabledStaff,
    CaseAlertCancellation? Cancellation);

public sealed record CaseAlertCancellation(CaseActivityActor CancelledBy, DateTimeOffset CancelledAtUtc)
{
    public string CancelledByName { get; init; } = ActorDisplayNames.FormerStaff;
}

/// <summary>Every alert of a Case, newest first, and the number of enabled staff accounts.</summary>
public sealed record CaseAlertList(IReadOnlyList<CaseAlertListing> Alerts, int EnabledStaff);

/// <summary>The Case alerts dialog's body source.</summary>
public sealed record CaseAlertsSection(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseAlertListing> Active,
    IReadOnlyList<CaseAlertListing> Past,
    int EnabledStaff);

/// <summary>
/// When a Case takes alert and pin actions. None is taken on a closed or
/// archived Case, whose alerts are not shown as a pop-up either. While a
/// colleague is editing, an alert is acknowledged and neither raised nor
/// cancelled.
/// </summary>
public static class CaseAlertActions
{
    public static bool MayAcknowledge(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Archive is null && !CaseLifecycleRules.IsTerminal(workflow.State);
    }

    public static bool MayManage(CaseWorkflowRecord workflow, bool colleagueIsEditing) =>
        MayAcknowledge(workflow) && !colleagueIsEditing;

    public static bool MayPin(CaseWorkflowRecord workflow) => MayAcknowledge(workflow);
}

public sealed record RaiseCaseAlertRequest(Guid CaseId, ActionActor Actor, string OperationKey, string Text);

public sealed record CaseAlertRequest(Guid CaseId, Guid AlertId, ActionActor Actor, string OperationKey);

public interface ICaseAlertStore
{
    /// <summary>Raises the alert, or recognises a repeat of it, and answers the alert's identifier.</summary>
    Task<Guid> RaiseAsync(
        RaiseCaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records that this actor has acknowledged the alert; a second acknowledgement by the same
    /// actor, or one of a cancelled alert, records nothing.
    /// </summary>
    Task AcknowledgeAsync(
        CaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>Cancels the alert for everyone; cancelling a cancelled alert records nothing.</summary>
    Task CancelAsync(
        CaseAlertRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken);
}

public sealed record SetCaseUrgencyRequest(Guid CaseId, ActionActor Actor, string OperationKey, bool IsUrgent, long ExpectedVersion);

public interface ICaseUrgencyStore
{
    Task<IReadOnlySet<Guid>> FindUrgentAsync(IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken);

    Task SetAsync(SetCaseUrgencyRequest request, DateTimeOffset occurredAtUtc, CancellationToken cancellationToken);
}

public sealed class SetCaseUrgency(ICaseUrgencyStore store, TimeProvider timeProvider)
{
    public const string MarkedEventType = "case_urgency_marked";
    public const string ClearedEventType = "case_urgency_cleared";
    public const string MarkedHistory = "Case marked as urgent";
    public const string ClearedHistory = "Urgent mark cleared";

    public Task ExecuteAsync(SetCaseUrgencyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseAlertRequests.RequireCasework(request.Actor, request.CaseId, request.OperationKey);
        return store.SetAsync(request with { OperationKey = request.OperationKey.Trim() },
            timeProvider.GetUtcNow(), cancellationToken);
    }
}

public sealed class RaiseCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_raised";
    public const int MaximumLength = 500;

    /// <summary>Answers the alert's identifier, which an acknowledgement or cancellation names.</summary>
    public Task<Guid> ExecuteAsync(RaiseCaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseAlertRequests.RequireCasework(request.Actor, request.CaseId, request.OperationKey);
        var text = request.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("An alert is required.", nameof(request));
        }

        if (text.Length > MaximumLength)
        {
            throw new ArgumentException($"An alert cannot exceed {MaximumLength} characters.", nameof(request));
        }

        return store.RaiseAsync(
            request with { Text = text, OperationKey = request.OperationKey.Trim() },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class AcknowledgeCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_acknowledged";

    public Task ExecuteAsync(CaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseAlertRequests.RequireCasework(request.Actor, request.CaseId, request.OperationKey);
        return store.AcknowledgeAsync(
            request with { OperationKey = request.OperationKey.Trim() },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class CancelCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_cancelled";

    public Task ExecuteAsync(CaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseAlertRequests.RequireCasework(request.Actor, request.CaseId, request.OperationKey);
        return store.CancelAsync(
            request with { OperationKey = request.OperationKey.Trim() },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class GetCaseAlertsSection(
    ICaseQueryStore store,
    ICaseAlertStore alerts,
    IStaffAccountQueries staffAccounts)
{
    public async Task<CaseAlertsSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var frame = query.Frame ?? await store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var list = await alerts.ListAsync(query.CaseId, cancellationToken);
        if (list.Alerts.Count == 0)
        {
            return new(frame, [], [], list.EnabledStaff);
        }

        var names = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccounts,
            CaseAlertRequests.StaffIds(list.Alerts.Select(item => item.Alert.RaisedBy)
                .Concat(list.Alerts.Where(item => item.Cancellation is not null)
                    .Select(item => item.Cancellation!.CancelledBy))),
            cancellationToken);
        var named = list.Alerts.Select(item => item with
        {
            Alert = item.Alert with { RaisedByName = CaseAlertRequests.Name(item.Alert.RaisedBy, names) },
            Cancellation = item.Cancellation is { } cancellation
                ? cancellation with { CancelledByName = CaseAlertRequests.Name(cancellation.CancelledBy, names) }
                : null
        }).ToArray();
        return new(
            frame,
            [.. named.Where(item => item.Cancellation is null)],
            [.. named.Where(item => item.Cancellation is not null)],
            list.EnabledStaff);
    }
}

internal static class CaseAlertRequests
{
    /// <summary>
    /// Urgency, alerts and pins are casework: the actors that hold casework (a member of staff
    /// and the Automation Actor) take them, and the Principal and system actors do not.
    /// </summary>
    public static void RequireCasework(ActionActor actor, Guid caseId, string operationKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
    }

    /// <summary>The staff accounts among <paramref name="actors"/>, whose names are read.</summary>
    public static IEnumerable<Guid> StaffIds(IEnumerable<CaseActivityActor> actors) =>
        actors.Select(actor => actor.StaffId).OfType<Guid>();

    public static string Name(CaseActivityActor actor, IReadOnlyDictionary<Guid, string> names) =>
        ActorDisplayNames.Resolve(actor.Kind, actor.SubjectId, names);
}
