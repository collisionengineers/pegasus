using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Web.Pages.Cases;
using Pegasus.Web.Presentation;
using TaskLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Tasks;

namespace Pegasus.Web.Mcp;

internal sealed record CaseTaskToolItem(
    [property: Description("The task. Pass it as taskId to pegasus_case_task_action assign, complete or cancel.")] Guid TaskId,
    string Description,
    [property: Description("Open, Scheduled, Completed or Cancelled.")] string State,
    [property: Description("The task's version: pass it as expectedTaskVersion to assign, complete or cancel.")] long Version,
    Guid? AssigneeId,
    [property: Description("The enabled assignee's name; null for Unassigned, including a task held by an account that is no longer enabled.")] string? AssigneeName,
    [property: Description("A Scheduled task's stage: the Case stage the task waits for; null for an ordinary or current-stage task.")] string? ScheduledStage,
    [property: Description("The task is the Case's Next action in place of the computed step (while it is open).")] bool TakesOverNextAction,
    bool CanAssign,
    bool CanComplete,
    bool CanCancel);

internal sealed record CaseTaskStageChoice(string Stage, string Label);

internal sealed record CaseTaskListToolResult(
    Guid CaseId,
    string Reference,
    [property: Description("The Case version: pass it as expectedVersion to pegasus_case_task_action.")] long CaseVersion,
    string CaseState,
    [property: Description("Whether the Tasks section offers its actions now. False for a Held, closed or archived Case and while a colleague is editing it.")] bool CanChange,
    IReadOnlyList<CaseTaskToolItem> Tasks,
    [property: Description("The enabled staff an open task can be assigned to, as the Assign choice lists them; empty when Assign is not offered.")] IReadOnlyList<CaseEngineerChoice> AssigneeChoices,
    [property: Description("The stages an add with when stage can wait for.")] IReadOnlyList<CaseTaskStageChoice> Stages,
    string TraceIdentifier);

internal sealed record CaseTaskActionToolResult(
    string Action,
    Guid CaseId,
    [property: Description("The Case version after the act.")] long CaseVersion,
    [property: Description("The task after the act. Its offers are in pegasus_case_task_list.")] CaseTaskResultItem Task,
    string OperationKey);

internal sealed record CaseTaskResultItem(
    Guid TaskId,
    string Description,
    string State,
    long Version,
    Guid? AssigneeId,
    string? ScheduledStage,
    bool TakesOverNextAction);

/// <summary>
/// Case tasks, as the Case's Tasks dialog takes them: read the list, then add, assign, complete or
/// cancel one through the same Core commands, fixed reasons and When choice as the page. A task
/// write takes the Case version and the Case's edit lease, as the page's does.
/// </summary>
[McpServerToolType]
internal sealed class CaseTaskMcpTools(
    IGetCaseSectionFrame getFrame,
    IGetCaseTasksSection getTasks,
    ICreateCaseTask createTask,
    IAssignCaseTask assignTask,
    ICompleteCaseTask completeTask,
    ICancelCaseTask cancelTask,
    ICaseWorkflowQueries workflows,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases)
{
    private static readonly string[] Actions = ["add", "assign", "complete", "cancel"];

    [McpServerTool(
        Name = "pegasus_case_task_list",
        Title = "List Case tasks",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists a Case's tasks as the Case's Tasks dialog does: open ones first, with each task's identifier, version, state, assignee and the acts it offers, the Case version to quote, the enabled staff an open task can be assigned to and the stages a task can wait for. A Scheduled task waits for its stage and opens when the Case reaches it; a task that takes over the Next action stands in for the computed step while it is open. canChange is false, and no task offers an act, for a Held, closed or archived Case and while a colleague is editing it. Pass a task's taskId and version to pegasus_case_task_action.")]
    public async Task<CaseTaskListToolResult> ListAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        CancellationToken cancellationToken = default) =>
        await auditor.CallAsync(
            "pegasus_case_task_list",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var frame = await getFrame.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The case was not found.");
                var colleagueIsEditing = frame.ActiveEditLease is { } lease
                    && !CaseEditAuthority.IsHolder(lease.HolderKind, lease.Holder, context.Actor);
                var section = await getTasks.ExecuteAsync(
                    new GetCaseSectionQuery(caseId, context.Actor, Frame: frame, ColleagueIsEditing: colleagueIsEditing),
                    cancellationToken) ?? throw new McpException("The case was not found.");
                var canChange = CaseTaskActions.MayChange(frame.Workflow, colleagueIsEditing);
                return new CaseTaskListToolResult(
                    caseId,
                    frame.Summary.Reference,
                    frame.Workflow.Version,
                    frame.Workflow.State.ToString(),
                    canChange,
                    [.. section.Tasks.Select(task => Map(task, section.AssigneeNames, canChange, section.AssigneeChoices.Count > 0))],
                    canChange ? section.AssigneeChoices : [],
                    [.. CaseTaskWhen.StageChoices.Select(choice => new CaseTaskStageChoice(choice.Value, choice.Label))],
                    context.TraceIdentifier);
            },
            cancellationToken);

    [McpServerTool(
        Name = "pegasus_case_task_action",
        Title = "Act on a Case task",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One Case task act, as the Case's Tasks dialog takes it, recording the page's fixed reason. add creates a task with a description and a When choice: ordinary (the default), current (the task takes over the Case's Next action now) or stage (it waits for a stage, named by stage, and takes over the Next action when it opens if takeOverNextAction is true), optionally assigned to a member of staff. assign hands an open or scheduled task to an enabled member of staff; a task cannot be unassigned. complete finishes an open task; a Scheduled task is not open yet and cannot be completed. cancel cancels an open or scheduled task. Each takes expectedVersion, the Case version from pegasus_case_task_list; assign, complete and cancel also take taskId and expectedTaskVersion from it. A task act is refused for a Held, closed or archived Case and while a colleague is editing it. An open task blocks only Archive.")]
    public async Task<CaseTaskActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("add, assign, complete or cancel.")] string action,
        [Description("assign, complete and cancel: the task, from pegasus_case_task_list taskId.")] Guid? taskId = null,
        [Description("assign, complete and cancel: the task's version, from pegasus_case_task_list.")] long? expectedTaskVersion = null,
        [Description("add: what the task is. Required; no length limit.")] string? description = null,
        [Description("add: when the task applies: ordinary (the default), current or stage.")] string? when = null,
        [Description("add with when stage: the stage the task waits for, from pegasus_case_task_list stages.")] string? stage = null,
        [Description("add with when stage: the task takes over the Next action when the stage is reached.")] bool takeOverNextAction = false,
        [Description("add and assign: the enabled member of staff, from pegasus_case_task_list assigneeChoices. Required for assign; optional for add.")] Guid? assigneeId = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        await auditor.CallAsync(
            "pegasus_case_task_action",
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

                // Every input is checked before the lease is claimed, so a malformed call claims nothing.
                var existing = Guid.Empty;
                var existingVersion = 0L;
                if (verb != "add")
                {
                    existing = AutomationMcpErrors.RequireId(taskId ?? Guid.Empty, "task identifier");
                    existingVersion = expectedTaskVersion
                        ?? throw new McpException($"The {verb} action needs expectedTaskVersion, from pegasus_case_task_list.");
                }

                if (verb == "assign" && assigneeId is null)
                {
                    throw new McpException("The assign action needs assigneeId, from pegasus_case_task_list assigneeChoices.");
                }

                (CaseLifecycleState? scheduledStage, bool takesOver) = (null, false);
                if (verb == "add")
                {
                    if (string.IsNullOrWhiteSpace(description))
                    {
                        throw new McpException("The add action needs description.");
                    }

                    try
                    {
                        (scheduledStage, takesOver) = CaseTaskWhen.Parse(when, stage, takeOverNextAction);
                    }
                    catch (ArgumentException refusal) when (refusal.ParamName == "when")
                    {
                        throw new McpException(
                            "when must be ordinary, current or stage, and stage one of: "
                            + string.Join(", ", CaseTaskWhen.StageChoices.Select(choice => choice.Value)) + ".");
                    }
                }

                var actor = context.Actor;
                var record = await leases.RunCaseAsync(
                    caseId,
                    expectedVersion,
                    editLeaseToken,
                    actor,
                    key,
                    token => verb switch
                    {
                        "add" => createTask.ExecuteAsync(
                            new(caseId, TaskIdFor(caseId, key), expectedVersion, actor, key, TaskLabels.AddReason, token,
                                description!, assigneeId, scheduledStage, takesOver),
                            cancellationToken),
                        "assign" => assignTask.ExecuteAsync(
                            new(caseId, existing, expectedVersion, existingVersion, actor, key, TaskLabels.AssignReason, token,
                                assigneeId),
                            cancellationToken),
                        "complete" => completeTask.ExecuteAsync(
                            new(caseId, existing, expectedVersion, existingVersion, actor, key, TaskLabels.CompleteReason, token),
                            cancellationToken),
                        _ => cancelTask.ExecuteAsync(
                            new(caseId, existing, expectedVersion, existingVersion, actor, key, TaskLabels.CancelReason, token),
                            cancellationToken)
                    },
                    cancellationToken);
                var workflow = await workflows.GetAsync(caseId, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                return new CaseTaskActionToolResult(
                    verb,
                    caseId,
                    workflow.Version,
                    new CaseTaskResultItem(
                        record.Id, record.Description, record.State.ToString(), record.Version, record.AssigneeId,
                        record.ScheduledStage?.ToString(), record.TakesOverNextAction),
                    key);
            },
            cancellationToken);

    /// <summary>
    /// The task's identifier for an add is the call's own, so a replay of the same key and inputs
    /// finds the task it created: Core compares the identifier with the recorded request.
    /// </summary>
    private static Guid TaskIdFor(Guid caseId, string operationKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"case-task:{caseId:D}:{operationKey}"))[..16]);

    private static CaseTaskToolItem Map(
        CaseTaskRecord task,
        IReadOnlyDictionary<Guid, string> names,
        bool canChange,
        bool canAssign)
    {
        var actionable = canChange && task.State is CaseTaskState.Open or CaseTaskState.Scheduled;
        return new CaseTaskToolItem(
            task.Id,
            task.Description,
            task.State.ToString(),
            task.Version,
            task.AssigneeId,
            task.AssigneeId is { } assignee && names.TryGetValue(assignee, out var name) ? name : null,
            task.ScheduledStage?.ToString(),
            task.TakesOverNextAction,
            actionable && canAssign,
            canChange && task.State == CaseTaskState.Open,
            actionable);
    }
}
