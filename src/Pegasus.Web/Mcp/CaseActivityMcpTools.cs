using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

internal sealed record CaseActivityEntryToolItem(
    [property: Description("The entry. A note's id is the noteId pegasus_case_activity_action pin_note and unpin_note take.")] Guid EntryId,
    string EventType,
    string Actor,
    string ActorKind,
    [property: Description("The member of staff did it through their connector.")] bool ViaConnector,
    DateTimeOffset OccurredAtUtc,
    [property: Description("A note's text, or an entry's reason.")] string? Text,
    [property: Description("Notes only: the note is pinned to the sidebar.")] bool Pinned,
    [property: Description("On a merged record's note, the record that still owns it: its reference.")] string? SourceReference);

internal sealed record CaseActivityPageToolItem(
    IReadOnlyList<CaseActivityEntryToolItem> Items,
    int Total,
    int Page,
    int PageCount);

internal sealed record CaseActivityQueryToolItem(
    [property: Description("The query: pass it as queryId to pegasus_case_query.")] Guid QueryId,
    [property: Description("Open or Done.")] string State,
    string Source,
    string? Channel,
    string? Details,
    string CategoryType,
    string? Category,
    DateTimeOffset RaisedAtUtc,
    string RaisedBy,
    DateTimeOffset? ClosedAtUtc,
    string? ClosedBy,
    string? AssignedTo,
    [property: Description("The e-mail that raised the query, when it came by e-mail: its subject.")] string? MessageSubject);

internal sealed record CaseActivityAlertToolItem(
    [property: Description("The alert: pass it as alertId to acknowledge_alert or cancel_alert.")] Guid AlertId,
    string Text,
    string RaisedBy,
    DateTimeOffset RaisedAtUtc,
    [property: Description("How many enabled staff have acknowledged it.")] int AcknowledgedBy,
    [property: Description("The member of staff this connection acts as has acknowledged it; false for the Automation Actor.")] bool AcknowledgedByYou,
    string? CancelledBy,
    DateTimeOffset? CancelledAtUtc);

internal sealed record CaseActivityToolResult(
    Guid CaseId,
    string Reference,
    [property: Description("The Case version: urgency acts take it as expectedVersion.")] long CaseVersion,
    string CaseState,
    bool IsUrgent,
    [property: Description("Raise and cancel an alert, and mark or clear urgency, are offered: false for a closed or archived Case and while a colleague is editing it.")] bool CanManageAlerts,
    [property: Description("Acknowledge an alert is offered: false for a closed or archived Case.")] bool CanAcknowledgeAlerts,
    [property: Description("Pin and unpin a note are offered: false for a closed or archived Case.")] bool CanPinNotes,
    [property: Description("The Case's own notes and merged records' notes, newest first, 50 a page.")] CaseActivityPageToolItem Notes,
    [property: Description("Every other history entry, newest first, 50 a page.")] CaseActivityPageToolItem History,
    [property: Description("Open queries first, then Done ones; withdrawn queries are not listed.")] IReadOnlyList<CaseActivityQueryToolItem> Queries,
    IReadOnlyList<CaseActivityAlertToolItem> ActiveAlerts,
    IReadOnlyList<CaseActivityAlertToolItem> PastAlerts,
    [property: Description("The number of enabled staff an alert is owed to.")] int EnabledStaff,
    string TraceIdentifier);

internal sealed record CaseActivityActionToolResult(
    string Action,
    Guid CaseId,
    string OperationKey);

/// <summary>
/// A Case's notes, history, queries and alerts as the Case page reads them, and the staff acts
/// that belong to a person (an urgent mark, an alert, a pin), through the same Core commands.
/// An alert, a pin and an urgent mark are a member of staff's: the Automation Actor takes none.
/// </summary>
[McpServerToolType]
internal sealed class CaseActivityMcpTools(
    IGetCaseSectionFrame getFrame,
    IGetCaseNotesSection getNotes,
    IGetCaseQueriesSection getQueries,
    GetCaseAlertsSection getAlerts,
    ICaseUrgencyStore urgency,
    SetCaseUrgency setUrgency,
    RaiseCaseAlert raiseAlert,
    AcknowledgeCaseAlert acknowledgeAlert,
    CancelCaseAlert cancelAlert,
    SetCaseNotePin setPin,
    AutomationMcpAuditor auditor)
{
    private static readonly string[] Actions =
        ["mark_urgent", "clear_urgent", "raise_alert", "acknowledge_alert", "cancel_alert", "pin_note", "unpin_note"];

    [McpServerTool(
        Name = "pegasus_case_activity_get",
        Title = "Get Case activity",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads what has been said and done on a Case, as the Case page reads it: Notes (the Case's own notes and those of merged records, each with whether it is pinned) and History (every other entry) each newest first, 50 an entry page; the Case's queries, open first; its active and past alerts, with whether the member of staff this connection acts as has acknowledged each; whether the Case is marked urgent; and the Case version urgency acts take. canManageAlerts, canAcknowledgeAlerts and canPinNotes say which acts are offered now.")]
    public async Task<CaseActivityToolResult> GetAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The Notes page, from 1.")] int notesPage = 1,
        [Description("The History page, from 1.")] int historyPage = 1,
        CancellationToken cancellationToken = default) =>
        await auditor.CallAsync(
            "pegasus_case_activity_get",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                if (notesPage < 1 || historyPage < 1)
                {
                    throw new McpException("The page must be 1 or more.");
                }

                var frame = await getFrame.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The case was not found.");
                var colleagueIsEditing = frame.ActiveEditLease is { } lease
                    && !CaseEditAuthority.IsHolder(lease.HolderKind, lease.Holder, context.Actor);
                var query = new GetCaseSectionQuery(
                    caseId, context.Actor, Frame: frame, ColleagueIsEditing: colleagueIsEditing,
                    NotesPage: notesPage, HistoryPage: historyPage);
                var notes = await getNotes.ExecuteAsync(query, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                var queries = await getQueries.ExecuteAsync(query, cancellationToken) ?? throw new McpException("The case was not found.");
                var alerts = await getAlerts.ExecuteAsync(query, cancellationToken) ?? throw new McpException("The case was not found.");
                var urgent = await urgency.FindUrgentAsync([caseId], cancellationToken);
                Guid? viewer = context.Actor.Kind == ActorKind.Staff && Guid.TryParse(context.Actor.SubjectId, out var staffId)
                    ? staffId
                    : null;
                return new CaseActivityToolResult(
                    caseId,
                    frame.Summary.Reference,
                    frame.Workflow.Version,
                    frame.Workflow.State.ToString(),
                    urgent.Contains(caseId),
                    CaseAlertActions.MayManage(frame.Workflow, colleagueIsEditing),
                    CaseAlertActions.MayAcknowledge(frame.Workflow),
                    CaseAlertActions.MayPin(frame.Workflow),
                    Page(notes.Notes, notes.PinnedNoteIds),
                    Page(notes.History, []),
                    [.. queries.Queries.Select(Map)],
                    [.. alerts.Active.Select(item => Map(item, viewer))],
                    [.. alerts.Past.Select(item => Map(item, viewer))],
                    alerts.EnabledStaff,
                    context.TraceIdentifier);
            },
            cancellationToken);

    [McpServerTool(
        Name = "pegasus_case_activity_action",
        Title = "Act on Case activity",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("As a member of staff, one Case act that belongs to a person: mark_urgent or clear_urgent (the Case version as expectedVersion), raise_alert (text, at most 500 characters), acknowledge_alert or cancel_alert (alertId from pegasus_case_activity_get), pin_note or unpin_note (noteId, a Notes entry's entryId; only the Case's own notes can be pinned). None takes an edit lease. The Automation Actor takes none of them: it is refused, and what it can do on a Case is in pegasus_case_note_add and pegasus_case_query. A closed or archived Case takes none, and a Case a colleague is editing takes no raise, cancel or urgency act.")]
    public async Task<CaseActivityActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("mark_urgent, clear_urgent, raise_alert, acknowledge_alert, cancel_alert, pin_note or unpin_note.")] string action,
        [Description("mark_urgent and clear_urgent: the Case version from pegasus_case_activity_get caseVersion.")] long? expectedVersion = null,
        [Description("raise_alert: the alert's words, at most 500 characters.")] string? text = null,
        [Description("acknowledge_alert and cancel_alert: the alert.")] Guid? alertId = null,
        [Description("pin_note and unpin_note: the note, from pegasus_case_activity_get notes entryId.")] Guid? noteId = null,
        CancellationToken cancellationToken = default) =>
        await auditor.CallAsync(
            "pegasus_case_activity_action",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var verb = action?.Trim() ?? string.Empty;
                if (!Actions.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The action must be one of: " + string.Join(", ", Actions) + ".");
                }

                var actor = context.Actor;
                if (actor.Kind != ActorKind.Staff)
                {
                    throw new McpException(
                        $"The {verb} action is a member of staff's: the Automation Actor takes no urgent mark, alert or pin.");
                }

                switch (verb)
                {
                    case "mark_urgent":
                    case "clear_urgent":
                        await setUrgency.ExecuteAsync(
                            new(caseId, actor, key, verb == "mark_urgent",
                                expectedVersion ?? throw new McpException($"The {verb} action needs expectedVersion, from pegasus_case_activity_get caseVersion.")),
                            cancellationToken);
                        break;
                    case "raise_alert":
                        await raiseAlert.ExecuteAsync(
                            new(caseId, actor, key, text ?? throw new McpException("The raise_alert action needs text.")),
                            cancellationToken);
                        break;
                    case "acknowledge_alert":
                        await acknowledgeAlert.ExecuteAsync(
                            new(caseId, AutomationMcpErrors.RequireId(alertId ?? Guid.Empty, "alert identifier"), actor, key),
                            cancellationToken);
                        break;
                    case "cancel_alert":
                        await cancelAlert.ExecuteAsync(
                            new(caseId, AutomationMcpErrors.RequireId(alertId ?? Guid.Empty, "alert identifier"), actor, key),
                            cancellationToken);
                        break;
                    default:
                        await setPin.ExecuteAsync(
                            new(caseId, AutomationMcpErrors.RequireId(noteId ?? Guid.Empty, "note identifier"), actor, key,
                                verb == "pin_note"),
                            cancellationToken);
                        break;
                }

                return new CaseActivityActionToolResult(verb, caseId, key);
            },
            cancellationToken);

    private static CaseActivityPageToolItem Page(CaseTimelinePage page, IReadOnlyList<Guid> pinned) =>
        new(
            [.. page.Items.Select(entry => new CaseActivityEntryToolItem(
                entry.EntryId,
                entry.EventType,
                entry.ActorDisplayName,
                entry.ActorKind,
                entry.ViaConnector,
                entry.OccurredAtUtc,
                entry.Reason,
                pinned.Contains(entry.EntryId),
                entry.ImageIntakeReference ?? entry.UnidentifiedReference))],
            page.Total,
            page.Page,
            page.PageCount);

    private static CaseActivityQueryToolItem Map(CaseQueryItem item) =>
        new(
            item.Id,
            item.IsOpen ? "Open" : "Done",
            item.Source.ToString(),
            item.Channel?.ToString(),
            item.Details,
            item.CategoryType.ToString(),
            item.Category?.ToString(),
            item.RaisedAtUtc,
            item.RaisedByDisplayName,
            item.ClosedAtUtc,
            item.ClosedByDisplayName,
            item.AssignedTo,
            item.Message?.Subject);

    private static CaseActivityAlertToolItem Map(CaseAlertListing item, Guid? viewer) =>
        new(
            item.Alert.AlertId,
            item.Alert.Text,
            item.Alert.RaisedByName,
            item.Alert.RaisedAtUtc,
            item.AcknowledgedByEnabledStaff,
            viewer is { } staff && item.Alert.AcknowledgedBy.Contains(staff),
            item.Cancellation?.CancelledByName,
            item.Cancellation?.CancelledAtUtc);
}
