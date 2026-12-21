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
    [property: Description("The task is set to take over the Case's Next action while it is open. Of several such open tasks the oldest is the step (nextActionTaskId); on a Held Case none is.")] bool TakesOverNextAction,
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
    [property: Description("The open task set to take over the Next action that is the Case's step in the computed step's place: the oldest when several are. Null on a Held Case, whose step stays the hold, on a closed or archived Case, and when no open task is set to take over.")] Guid? NextActionTaskId,
    IReadOnlyList<CaseTaskToolItem> Tasks,
    [property: Description("The enabled staff an open or Scheduled task can be assigned to, as the Assign choice lists them. Empty when canChange is false, or when no task offers Assign and no task names an assignee. The staff of pegasus_vocabulary_get are the same people.")] IReadOnlyList<CaseEngineerChoice> AssigneeChoices,
    [property: Description("The stages an add with when stage can wait for.")] IReadOnlyList<CaseTaskStageChoice> Stages,
    string TraceIdentifier);

internal sealed record CaseTaskResultItem(
    Guid TaskId,
    string Description,
    string State,
    long Version,
    Guid? AssigneeId,
    string? ScheduledStage,
    bool TakesOverNextAction);

internal sealed record CaseTaskActionToolResult(
    string Action,
    Guid CaseId,
    [property: Description("The Case version after the act, as it stood when the act was recorded.")] long CaseVersion,
    [property: Description("The task after the act. Its offers are in pegasus_case_task_list.")] CaseTaskResultItem Task,
    string OperationKey);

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
    ICaseTaskQueries taskQueries,
    ICaseTaskStore taskStore,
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
    [Description("Lists a Case's tasks as the Case's Tasks dialog does: open ones first, with each task's identifier, version, state, assignee and the acts it offers, the Case version to quote, the enabled staff an open or Scheduled task can be assigned to and the stages a task can wait for. A Scheduled task waits for its stage and opens when the Case reaches it, and one scheduled for a stage the Case is already at or past opens at once. takesOverNextAction is a task's own choice; nextActionTaskId is the open task set to take over that is the Case's step in the computed step's place, the oldest when several are, and null on a Held Case, whose step stays the hold, and on a closed or archived Case. canChange is false, and no task offers an act, for a Held, closed or archived Case and while a colleague is editing it. Pass a task's taskId and version to pegasus_case_task_action.")]
    public async Task<CaseTaskListToolResult> ListAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_case_task_list",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (frame, colleagueIsEditing) = await ReadFrameAsync(caseId, context.Actor, cancellationToken);
                var section = await getTasks.ExecuteAsync(
                    new GetCaseSectionQuery(caseId, context.Actor, Frame: frame, ColleagueIsEditing: colleagueIsEditing),
                    cancellationToken) ?? throw new McpException("The case was not found.");
                var canChange = CaseTaskActions.MayChange(frame.Workflow, colleagueIsEditing);
                // As the page frame reads it: only where a task could replace the step, the oldest set to take over.
                var nextAction = CaseTaskSchedule.CanReplaceNextAction(frame.Workflow)
                    ? await taskQueries.FindTakeoverAsync(caseId, cancellationToken)
                    : null;
                return new CaseTaskListToolResult(
                    caseId,
                    frame.Summary.Reference,
                    frame.Workflow.Version,
                    frame.Workflow.State.ToString(),
                    canChange,
                    nextAction?.Id,
                    [.. section.Tasks.Select(task => Map(task, section.AssigneeNames, canChange, section.AssigneeChoices.Count > 0))],
                    canChange ? section.AssigneeChoices : [],
                    [.. CaseTaskWhen.StageChoices.Select(choice => new CaseTaskStageChoice(choice.Value, choice.Label))],
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_case_task_action",
        Title = "Act on a Case task",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One Case task act, as the Case's Tasks dialog takes it, recording the page's fixed reason. add creates an unassigned task with a description and a When choice: ordinary (the default), current (the task is set to take over the Case's Next action) or stage (it waits for a stage, named by stage, and is set to take over the Next action when it opens if takeOverNextAction is true). assign hands an open or scheduled task to an enabled member of staff; a task cannot be unassigned. complete finishes an open task; a Scheduled task is not open yet and cannot be completed. cancel cancels an open or scheduled task. A task scheduled for a stage the Case is already at or past opens at once; of several open tasks set to take over the Next action the oldest is the step, and on a Held Case none is. Each takes expectedVersion, the Case version from pegasus_case_task_list; assign, complete and cancel also take taskId and expectedTaskVersion from it. The same act sent again under the same operation key and inputs is answered with the task it recorded. An input another act takes is refused. A task act is refused for a Held, closed or archived Case and while a colleague is editing it. An open task blocks only Archive.")]
    public async Task<CaseTaskActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("add, assign, complete or cancel.")] string action,
        [Description("assign, complete and cancel: the task, from pegasus_case_task_list taskId.")] Guid? taskId = null,
        [Description("assign, complete and cancel: the task's version, from pegasus_case_task_list.")] long? expectedTaskVersion = null,
        [Description("add: what the task is. Required; no length limit.")] string? description = null,
        [Description("add: when the task applies: ordinary (the default), current or stage.")] string? when = null,
        [Description("add with when stage: the stage the task waits for, one of pegasus_case_task_list stages.")] string? stage = null,
        [Description("add with when stage: the task is set to take over the Next action when the stage is reached.")] bool takeOverNextAction = false,
        [Description("assign: the enabled member of staff, an id from pegasus_case_task_list assigneeChoices or pegasus_vocabulary_get staff.")] Guid? assigneeId = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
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

                // Every input is checked before anything is read for the write, claimed or recorded,
                // so a malformed call claims nothing. An input another act takes is refused, never
                // dropped: each of the dialog's acts takes its own.
                var actor = context.Actor;
                RefuseForeignInputs(verb, taskId, expectedTaskVersion, description, when, stage, takeOverNextAction, assigneeId);
                CreateCaseTaskRequest? create = null;
                ExistingCaseTaskMutationRequest? existing = null;
                if (verb == "add")
                {
                    if (string.IsNullOrWhiteSpace(description))
                    {
                        throw new McpException("The add action needs description.");
                    }

                    var (scheduledStage, takesOver) = ParseWhen(when, stage, takeOverNextAction);
                    create = new CreateCaseTaskRequest(
                        caseId, TaskIdFor(caseId, key), expectedVersion, actor, key, TaskLabels.AddReason, string.Empty,
                        description, null, scheduledStage, takesOver);
                }
                else
                {
                    var id = AutomationMcpErrors.RequireId(taskId ?? Guid.Empty, "task identifier");
                    var taskVersion = expectedTaskVersion
                        ?? throw new McpException($"The {verb} action needs expectedTaskVersion, from pegasus_case_task_list.");
                    existing = verb switch
                    {
                        "assign" => assigneeId is { } assignee
                            ? new AssignCaseTaskRequest(caseId, id, expectedVersion, taskVersion, actor, key, TaskLabels.AssignReason, string.Empty, assignee)
                            : throw new McpException("The assign action needs assigneeId."),
                        "complete" => new CompleteCaseTaskRequest(caseId, id, expectedVersion, taskVersion, actor, key, TaskLabels.CompleteReason, string.Empty),
                        _ => new CancelCaseTaskRequest(caseId, id, expectedVersion, taskVersion, actor, key, TaskLabels.CancelReason, string.Empty)
                    };
                }

                // A repeat of a recorded act is answered from the record before anything is read
                // for the write or any lease is claimed, whether or not the caller presents a token:
                // the Case may since have been held, archived or taken over by a colleague. A lease
                // token is no part of an act's identity.
                CaseTaskRecord? replayed;
                try
                {
                    replayed = create is not null
                        ? await taskStore.FindReplayAsync(create, cancellationToken)
                        : await taskStore.FindReplayAsync(existing!, cancellationToken);
                }
                catch (KeyNotFoundException exception)
                {
                    throw new McpException(exception.Message);
                }

                var record = replayed ?? await WriteAsync(create, existing, caseId, expectedVersion, editLeaseToken, actor, key, cancellationToken);
                return new CaseTaskActionToolResult(
                    verb,
                    caseId,
                    record.CaseVersion,
                    new CaseTaskResultItem(
                        record.Id, record.Description, record.State.ToString(), record.Version, record.AssigneeId,
                        record.ScheduledStage?.ToString(), record.TakesOverNextAction),
                    key);
            },
            cancellationToken);
    }

    /// <summary>
    /// One task act under the Case's lease. The Tasks dialog offers its acts only where Core's
    /// <see cref="CaseTaskActions.MayChange"/> says, so a write the page would not offer is
    /// refused before a lease is claimed. A caller that presents no token claims the Case for this
    /// one command under a key of its own: a retry whose first attempt recorded nothing needs a
    /// fresh claim.
    /// </summary>
    private async Task<CaseTaskRecord> WriteAsync(
        CreateCaseTaskRequest? create,
        ExistingCaseTaskMutationRequest? existing,
        Guid caseId,
        long expectedVersion,
        string? editLeaseToken,
        ActionActor actor,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var (frame, colleagueIsEditing) = await ReadFrameAsync(caseId, actor, cancellationToken);
        if (!CaseTaskActions.MayChange(frame.Workflow, colleagueIsEditing))
        {
            var offered = create is not null ? "add" : existing switch
            {
                AssignCaseTaskRequest => "assign",
                CompleteCaseTaskRequest => "complete",
                CancelCaseTaskRequest => "cancel",
                _ => throw new InvalidOperationException("An act on an existing task assigns, completes or cancels it.")
            };
            throw new McpException(
                $"{offered} is not offered on this Case; pegasus_case_task_list says whether its tasks can be changed.");
        }

        try
        {
            return await leases.RunCaseAsync(
                caseId,
                expectedVersion,
                editLeaseToken,
                actor,
                OneCommandEditAuthority.DeriveOperationKey(operationKey, $":{Guid.NewGuid():N}"),
                token => create is not null
                    ? createTask.ExecuteAsync(create with { EditLeaseToken = token }, cancellationToken)
                    : existing switch
                    {
                        AssignCaseTaskRequest assign => assignTask.ExecuteAsync(assign with { EditLeaseToken = token }, cancellationToken),
                        CompleteCaseTaskRequest complete => completeTask.ExecuteAsync(complete with { EditLeaseToken = token }, cancellationToken),
                        CancelCaseTaskRequest cancel => cancelTask.ExecuteAsync(cancel with { EditLeaseToken = token }, cancellationToken),
                        _ => throw new InvalidOperationException("An act on an existing task assigns, completes or cancels it.")
                    },
                cancellationToken);
        }
        catch (KeyNotFoundException exception)
        {
            throw new McpException(exception.Message);
        }
    }

    private async Task<(CaseSectionFrame Frame, bool ColleagueIsEditing)> ReadFrameAsync(
        Guid caseId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var frame = await getFrame.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The case was not found.");
        return (frame, frame.ActiveEditLease is { } lease && !CaseEditAuthority.IsHolder(lease.HolderKind, lease.Holder, actor));
    }

    /// <summary>
    /// The task's identifier for an add is the call's own, so the same act sent again asks for
    /// the task it created: Core compares the identifier with the recorded request.
    /// </summary>
    private static Guid TaskIdFor(Guid caseId, string operationKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"case-task:{caseId:D}:{operationKey}"))[..16]);

    /// <summary>
    /// An input that belongs to another of the dialog's acts is refused rather than dropped.
    /// </summary>
    private static void RefuseForeignInputs(
        string verb,
        Guid? taskId,
        long? expectedTaskVersion,
        string? description,
        string? when,
        string? stage,
        bool takeOverNextAction,
        Guid? assigneeId)
    {
        if (assigneeId is not null && verb != "assign")
        {
            throw new McpException(
                verb == "add" ? "The add action takes no assigneeId; assign is its own act." : $"The {verb} action takes no assigneeId.");
        }

        var foreign = new List<string>();
        if (verb == "add")
        {
            if (taskId is not null)
            {
                foreign.Add("taskId");
            }

            if (expectedTaskVersion is not null)
            {
                foreign.Add("expectedTaskVersion");
            }

            if (foreign.Count > 0)
            {
                throw new McpException($"The add action takes no {string.Join(", ", foreign)}.");
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            foreign.Add("description");
        }

        if (!string.IsNullOrWhiteSpace(when))
        {
            foreign.Add("when");
        }

        if (!string.IsNullOrWhiteSpace(stage))
        {
            foreign.Add("stage");
        }

        if (takeOverNextAction)
        {
            foreign.Add("takeOverNextAction");
        }

        if (foreign.Count > 0)
        {
            throw new McpException($"The {verb} action takes no {string.Join(", ", foreign)}.");
        }
    }

    /// <summary>
    /// The When choice and its stage, each one name the New task dialog offers. A number or a
    /// comma-combined name also parses as a stage, so the stage is checked against the offered
    /// names first. A stage is named only with when stage, and only once; an ordinary task takes
    /// over nothing.
    /// </summary>
    private static (CaseLifecycleState? Stage, bool TakesOverNextAction) ParseWhen(string? when, string? stage, bool takeOverNextAction)
    {
        var choice = string.IsNullOrWhiteSpace(when) ? CaseTaskWhen.Ordinary : when.Trim();
        var namedStage = stage?.Trim();
        if (!string.IsNullOrWhiteSpace(namedStage) && choice != CaseTaskWhen.Stage
            && !choice.StartsWith(CaseTaskWhen.Stage + ":", StringComparison.Ordinal))
        {
            throw new McpException("add takes stage only with when stage.");
        }

        if (choice.StartsWith(CaseTaskWhen.Stage + ":", StringComparison.Ordinal))
        {
            // The dialog also posts the kind and the stage together.
            var posted = choice[(CaseTaskWhen.Stage.Length + 1)..];
            if (!string.IsNullOrWhiteSpace(namedStage) && !string.Equals(posted, namedStage, StringComparison.Ordinal))
            {
                throw new McpException("add names two stages; name one.");
            }

            namedStage = posted;
            choice = CaseTaskWhen.Stage;
        }

        if (choice == CaseTaskWhen.Ordinary && takeOverNextAction)
        {
            throw new McpException("An ordinary task takes no takeOverNextAction.");
        }

        if (choice == CaseTaskWhen.Stage
            && (namedStage is null || !CaseTaskWhen.StageChoices.Any(item => string.Equals(item.Value, namedStage, StringComparison.Ordinal))))
        {
            throw new McpException(
                "add with when stage needs stage, one of: "
                + string.Join(", ", CaseTaskWhen.StageChoices.Select(item => item.Value)) + ".");
        }

        try
        {
            return CaseTaskWhen.Parse(choice, namedStage, takeOverNextAction);
        }
        catch (ArgumentException refusal) when (refusal.ParamName == "when")
        {
            throw new McpException("when must be ordinary, current or stage.");
        }
    }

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
