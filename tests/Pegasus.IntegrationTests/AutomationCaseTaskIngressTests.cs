using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Case tasks through the Automation MCP (G2 of #2875): the list reads what the Tasks dialog does,
/// and each act goes through the dialog's Core commands with its fixed reason.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationCaseTaskIngressTests
{
    [Fact]
    public async Task TasksAreAddedScheduledAssignedCompletedAndCancelledThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await AutomationCaseLifecycleIngressTests.SeedEngineerAsync(host, "task-engineer");
        var version = await GetWorkflowVersionAsync(host, caseId);
        var rpc = 0;

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.True(list.GetProperty("canChange").GetBoolean());
            Assert.Empty(list.GetProperty("tasks").EnumerateArray());
            Assert.Empty(list.GetProperty("assigneeChoices").EnumerateArray());
            Assert.Equal(version, list.GetProperty("caseVersion").GetInt64());
            Assert.Contains(
                list.GetProperty("stages").EnumerateArray(),
                stage => stage.GetProperty("stage").GetString() == nameof(CaseLifecycleState.ReportSent));
        }

        // A malformed act is refused before anything is claimed, and leaves the Case where it was.
        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-no-text", action = "add" }, "The add action needs description."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-when", action = "add", description = "x", when = "tomorrow" }, "when must be ordinary, current or stage."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-unoffered-stage", action = "add", description = "x", when = "stage", stage = "Held" }, "add with when stage needs stage, one of: NotReady, Review, ReportPreparation, ReportSent."),
            // A number, a comma-combined name and the dialog's combined syntax all parse as a stage.
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-numbered-stage", action = "add", description = "x", when = "stage", stage = "3" }, "add with when stage needs stage, one of:"),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-combined-stage", action = "add", description = "x", when = "stage:Held, Review" }, "add with when stage needs stage, one of:"),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-no-id", action = "complete" }, "A non-empty task identifier is required."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-no-assignee", action = "assign", taskId = Guid.NewGuid(), expectedTaskVersion = 0 }, "The assign action needs assigneeId."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-action", action = "delete" }, "The action must be one of: add, assign, complete, cancel."),
            // An input another act takes is refused, never dropped.
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-add-assignee", action = "add", description = "x", assigneeId = engineerId }, "The add action takes no assigneeId; assign is its own act."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-add-own-task", action = "add", description = "x", taskId = Guid.NewGuid(), expectedTaskVersion = 0 }, "The add action takes no taskId, expectedTaskVersion."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-ordinary-stage", action = "add", description = "x", stage = "Review" }, "add takes stage only with when stage."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-two-stages", action = "add", description = "x", when = "stage:Review", stage = "ReportSent" }, "add names two stages; name one."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-ordinary-takeover", action = "add", description = "x", takeOverNextAction = true }, "An ordinary task takes no takeOverNextAction."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-complete-foreign", action = "complete", taskId = Guid.NewGuid(), expectedTaskVersion = 0, description = "x", when = "current", takeOverNextAction = true }, "The complete action takes no description, when, takeOverNextAction."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-cancel-assignee", action = "cancel", taskId = Guid.NewGuid(), expectedTaskVersion = 0, assigneeId = engineerId }, "The cancel action takes no assigneeId."),
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-assign-foreign", action = "assign", taskId = Guid.NewGuid(), expectedTaskVersion = 0, assigneeId = engineerId, stage = "Review" }, "The assign action takes no stage.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Equal(version, await GetWorkflowVersionAsync(host, caseId));
        Assert.Equal(0, await CountTasksAsync(host, caseId));

        Guid ordinary;
        long ordinaryVersion;
        const string addKey = "mcp:task-add-ordinary";

        // The first add is made under a lease the Automation Actor holds, then the lease is ended.
        var (leaseVersion, leaseToken) = await BeginEditAsync(client, token, caseId, version, 90);
        Assert.Equal(version, leaseVersion);
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = addKey,
            action = "add",
            description = "Ring the repairer about the parts.",
            editLeaseToken = leaseToken
        })))
        {
            var result = await ReadStructuredContentAsync(added);
            var task = result.GetProperty("task");
            Assert.Equal("Open", task.GetProperty("state").GetString());
            Assert.Equal(JsonValueKind.Null, task.GetProperty("assigneeId").ValueKind);
            ordinary = task.GetProperty("taskId").GetGuid();
            ordinaryVersion = task.GetProperty("version").GetInt64();
            Assert.Equal(version + 1, result.GetProperty("caseVersion").GetInt64());
            version = result.GetProperty("caseVersion").GetInt64();
        }

        using (var ended = await PostMcpAsync(client, token, ToolCallPayload(93, "pegasus_edit_end", new
        {
            recordKind = "Case", recordId = caseId, editLeaseToken = leaseToken, operationKey = "mcp:task-lease-end"
        })))
        {
            _ = await ReadStructuredContentAsync(ended);
        }

        // A Scheduled task, so the Case moves on before the first add is sent again.
        Guid scheduled;
        long scheduledVersion;
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:task-add-scheduled",
            action = "add",
            description = "Chase the report when it is sent.",
            when = "stage",
            stage = nameof(CaseLifecycleState.ReportSent),
            takeOverNextAction = true
        })))
        {
            var result = await ReadStructuredContentAsync(added);
            var task = result.GetProperty("task");
            Assert.Equal("Scheduled", task.GetProperty("state").GetString());
            Assert.Equal(nameof(CaseLifecycleState.ReportSent), task.GetProperty("scheduledStage").GetString());
            Assert.True(task.GetProperty("takesOverNextAction").GetBoolean());
            scheduled = task.GetProperty("taskId").GetGuid();
            scheduledVersion = task.GetProperty("version").GetInt64();
            version = result.GetProperty("caseVersion").GetInt64();
        }

        // The same act under the same key is answered with the task it recorded, after the Case
        // has moved on: with no lease to claim, with the token of the lease that is gone, and
        // while a colleague holds the Case. Other inputs under that key are refused.
        using var desktopColleague = CreateConnector(host);
        var (_, colleagueToken) = await SignedInStaffAsync(host, desktopColleague, "task-colleague", StaffRole.User);
        var (_, colleagueLease) = await BeginEditAsync(desktopColleague, colleagueToken, caseId, version, 91);
        foreach (var editLeaseToken in new string?[] { null, leaseToken })
        {
            using var again = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
            {
                caseId,
                expectedVersion = version - 2,
                operationKey = addKey,
                action = "add",
                description = "Ring the repairer about the parts.",
                editLeaseToken
            }));
            {
                var result = await ReadStructuredContentAsync(again);
                Assert.Equal(ordinary, result.GetProperty("task").GetProperty("taskId").GetGuid());
                Assert.Equal(version - 1, result.GetProperty("caseVersion").GetInt64());
            }
        }

        // A colleague holding the Case refuses a new act of the Automation Actor.
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-under-colleague", action = "add", description = "Not while a colleague edits."
        })))
        {
            Assert.Contains("add is not offered on this Case", await RefusalAsync(refused), StringComparison.Ordinal);
        }

        using (var ended = await PostMcpAsync(desktopColleague, colleagueToken, ToolCallPayload(92, "pegasus_edit_end", new
        {
            recordKind = "Case", recordId = caseId, editLeaseToken = colleagueLease, operationKey = "mcp:task-colleague-lease-end"
        })))
        {
            _ = await ReadStructuredContentAsync(ended);
        }

        // Another description, or the Case version the retry reads now, is another request.
        foreach (var (description, expectedVersion) in new[] { ("A different task.", version - 2), ("Ring the repairer about the parts.", version - 1) })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
            {
                caseId,
                expectedVersion,
                operationKey = addKey,
                action = "add",
                description
            }));
            Assert.Contains("with different inputs", await RefusalAsync(refused), StringComparison.Ordinal);
        }

        Assert.Equal(2, await CountTasksAsync(host, caseId));
        Assert.Equal(version, await GetWorkflowVersionAsync(host, caseId));

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            var tasks = list.GetProperty("tasks").EnumerateArray().ToDictionary(task => task.GetProperty("taskId").GetGuid());
            Assert.Equal(2, tasks.Count);
            Assert.Equal("Open", tasks[ordinary].GetProperty("state").GetString());
            Assert.True(tasks[ordinary].GetProperty("canComplete").GetBoolean());
            Assert.Equal("Scheduled", tasks[scheduled].GetProperty("state").GetString());
            Assert.False(tasks[scheduled].GetProperty("canComplete").GetBoolean());
            Assert.True(tasks[scheduled].GetProperty("canCancel").GetBoolean());
            Assert.Contains(
                list.GetProperty("assigneeChoices").EnumerateArray(),
                choice => choice.GetProperty("staffId").GetGuid() == engineerId);
        }

        // A Scheduled task is not open yet: complete is refused. A stale task version is refused.
        using (var early = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-complete-early", action = "complete",
            taskId = scheduled, expectedTaskVersion = scheduledVersion
        })))
        {
            Assert.Contains("open", await RefusalAsync(early), StringComparison.OrdinalIgnoreCase);
        }

        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-stale", action = "assign",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion + 5, assigneeId = engineerId
        })))
        {
            Assert.Contains("not expected version", await RefusalAsync(stale), StringComparison.Ordinal);
        }

        using (var nobody = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-nobody", action = "assign",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion, assigneeId = Guid.NewGuid()
        })))
        {
            Assert.Contains("does not exist", await RefusalAsync(nobody), StringComparison.Ordinal);
        }

        // A task of another Case, or none, is refused in so many words rather than as a fault.
        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-missing", action = "assign",
            taskId = Guid.NewGuid(), expectedTaskVersion = 0, assigneeId = engineerId
        })))
        {
            Assert.Contains("was not found on case", await RefusalAsync(missing), StringComparison.Ordinal);
        }

        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign", action = "assign",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion, assigneeId = engineerId
        })))
        {
            var result = await ReadStructuredContentAsync(assigned);
            Assert.Equal(engineerId, result.GetProperty("task").GetProperty("assigneeId").GetGuid());
            ordinaryVersion = result.GetProperty("task").GetProperty("version").GetInt64();
            version = result.GetProperty("caseVersion").GetInt64();
        }

        long completedAt;
        using (var completed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-complete", action = "complete",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion
        })))
        {
            var result = await ReadStructuredContentAsync(completed);
            Assert.Equal("Completed", result.GetProperty("task").GetProperty("state").GetString());
            completedAt = result.GetProperty("caseVersion").GetInt64();
            version = completedAt;
        }

        // An act on an existing task is answered again under its key and inputs.
        using (var again = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version - 1, operationKey = "mcp:task-complete", action = "complete",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion
        })))
        {
            var result = await ReadStructuredContentAsync(again);
            Assert.Equal("Completed", result.GetProperty("task").GetProperty("state").GetString());
            Assert.Equal(completedAt, result.GetProperty("caseVersion").GetInt64());
        }

        // A Scheduled task takes Assign too.
        const string assignScheduledKey = "mcp:task-assign-scheduled";
        var (caseVersionAsked, taskVersionAsked) = (version, scheduledVersion);
        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = caseVersionAsked, operationKey = assignScheduledKey, action = "assign",
            taskId = scheduled, expectedTaskVersion = taskVersionAsked, assigneeId = engineerId
        })))
        {
            var result = await ReadStructuredContentAsync(assigned);
            Assert.Equal(engineerId, result.GetProperty("task").GetProperty("assigneeId").GetGuid());
            scheduledVersion = result.GetProperty("task").GetProperty("version").GetInt64();
            version = result.GetProperty("caseVersion").GetInt64();
        }

        // The same assign under its key is another request when only the task version differs, and when only the Case version does.
        foreach (var (caseVersion, taskVersion) in new[] { (caseVersionAsked, taskVersionAsked + 1), (caseVersionAsked + 1, taskVersionAsked) })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
            {
                caseId, expectedVersion = caseVersion, operationKey = assignScheduledKey, action = "assign",
                taskId = scheduled, expectedTaskVersion = taskVersion, assigneeId = engineerId
            }));
            Assert.Contains("with different inputs", await RefusalAsync(refused), StringComparison.Ordinal);
        }

        using (var cancelled = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-cancel", action = "cancel",
            taskId = scheduled, expectedTaskVersion = scheduledVersion
        })))
        {
            Assert.Equal("Cancelled", (await ReadStructuredContentAsync(cancelled)).GetProperty("task").GetProperty("state").GetString());
        }

        // The page's fixed reasons are the history's reasons, and the acts are the Automation Actor's.
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var events = await db.CaseWorkflowEvents.AsNoTracking()
            .Where(row => row.CaseId == caseId && row.EventType.StartsWith("case_task_"))
            .ToListAsync();
        Assert.Equal(6, events.Count);
        Assert.Contains(events, row => row.Reason == "Added from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Assigned from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Completed from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Cancelled from the Tasks section");
        Assert.All(events, row => Assert.Equal(nameof(Pegasus.Core.Identity.ActorKind.Automation), row.ActorKind));
    }

    [Fact]
    public async Task AHeldCaseListsItsTasksWithoutActionsAndRefusesANewAct()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var before = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var engineerId = await AutomationCaseLifecycleIngressTests.SeedEngineerAsync(mcpFactory, "task-held-engineer");
        Guid taskId;
        long taskVersion;

        // A task added under a lease the Automation Actor held, before the Case was held.
        var (_, leaseToken) = await BeginEditAsync(client, token, caseId, before, 1);
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = before, operationKey = "mcp:task-before-held", action = "add", description = "Added before the hold.", editLeaseToken = leaseToken
        })))
        {
            var task = (await ReadStructuredContentAsync(added)).GetProperty("task");
            Assert.Equal("Open", task.GetProperty("state").GetString());
            taskId = task.GetProperty("taskId").GetGuid();
            taskVersion = task.GetProperty("version").GetInt64();
        }
        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = before + 1, operationKey = "mcp:task-assign-before-held", action = "assign",
            taskId, expectedTaskVersion = taskVersion, assigneeId = engineerId, editLeaseToken = leaseToken
        })))
            _ = await ReadStructuredContentAsync(assigned);

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.Held)} WHERE CaseId = {caseId}");
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // The act it recorded is answered again, with the token of the lease that still stands.
        using (var again = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = before, operationKey = "mcp:task-before-held", action = "add", description = "Added before the hold.", editLeaseToken = leaseToken
        })))
        {
            Assert.Equal("Open", (await ReadStructuredContentAsync(again)).GetProperty("task").GetProperty("state").GetString());
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.False(list.GetProperty("canChange").GetBoolean());
            var task = Assert.Single(list.GetProperty("tasks").EnumerateArray());
            Assert.Equal(engineerId, task.GetProperty("assigneeId").GetGuid());
            Assert.Equal($"task-held-engineer-{engineerId:N}", task.GetProperty("assigneeName").GetString());
            Assert.Empty(list.GetProperty("assigneeChoices").EnumerateArray());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-held", action = "add", description = "A held task."
        })))
        {
            Assert.Contains(
                "add is not offered on this Case",
                await RefusalAsync(refused),
                StringComparison.Ordinal);
        }

        Assert.Equal(1, await CountTasksAsync(mcpFactory, caseId));
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
    }

    [Fact]
    public async Task AScheduledTaskAloneOffersAssigneeChoicesBeforeItNamesAnAssignee()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await AutomationCaseLifecycleIngressTests.SeedEngineerAsync(mcpFactory, "task-scheduled-engineer");
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        Guid scheduled;
        long scheduledVersion;
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-lone-scheduled", action = "add",
            description = "Chase the report when it is sent.", when = "stage", stage = nameof(CaseLifecycleState.ReportSent)
        })))
        {
            var task = (await ReadStructuredContentAsync(added)).GetProperty("task");
            scheduled = task.GetProperty("taskId").GetGuid();
            scheduledVersion = task.GetProperty("version").GetInt64();
            version++;
        }

        // A Scheduled task offers Assign even before it names an assignee.
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            var task = Assert.Single(list.GetProperty("tasks").EnumerateArray());
            Assert.Equal(scheduled, task.GetProperty("taskId").GetGuid());
            Assert.True(task.GetProperty("canAssign").GetBoolean());
            Assert.Contains(list.GetProperty("assigneeChoices").EnumerateArray(),
                choice => choice.GetProperty("staffId").GetGuid() == engineerId);
        }

        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-lone-assign", action = "assign",
            taskId = scheduled, expectedTaskVersion = scheduledVersion, assigneeId = engineerId
        })))
        {
            _ = await ReadStructuredContentAsync(assigned);
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.Contains(
                list.GetProperty("assigneeChoices").EnumerateArray(),
                choice => choice.GetProperty("staffId").GetGuid() == engineerId);
        }
    }

    [Fact]
    public async Task OfTwoTasksSetToTakeOverTheOldestIsTheStepAndAHeldCaseHasNone()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // The earlier task sorts last by its description; the step is the earlier one.
        Guid oldest;
        Guid newest;
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-takeover-z", action = "add",
            description = "Zebra: ring the repairer.", when = "current"
        })))
        {
            oldest = (await ReadStructuredContentAsync(added)).GetProperty("task").GetProperty("taskId").GetGuid();
            version++;
        }

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-takeover-a", action = "add",
            description = "Alpha: ring the insurer.", when = "current"
        })))
        {
            newest = (await ReadStructuredContentAsync(added)).GetProperty("task").GetProperty("taskId").GetGuid();
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            var tasks = list.GetProperty("tasks").EnumerateArray().ToArray();
            Assert.Equal(
                [newest, oldest],
                tasks.Select(task => task.GetProperty("taskId").GetGuid()).ToArray());
            Assert.All(tasks, task => Assert.True(task.GetProperty("takesOverNextAction").GetBoolean()));
            Assert.Equal(oldest, list.GetProperty("nextActionTaskId").GetGuid());
        }

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.Held)} WHERE CaseId = {caseId}");
        }

        // Both tasks keep their choice; a Held Case's step stays the hold.
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.All(
                list.GetProperty("tasks").EnumerateArray(),
                task => Assert.True(task.GetProperty("takesOverNextAction").GetBoolean()));
            Assert.Equal(JsonValueKind.Null, list.GetProperty("nextActionTaskId").ValueKind);
        }
    }

    /// <summary>
    /// A refused call's own words, decoded: the raw JSON escapes an apostrophe.
    /// </summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response)
    {
        using var document = await ReadJsonRpcAsync(response);
        var result = document.RootElement.GetProperty("result");
        Assert.True(
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            "Expected a refused tool call: " + result);
        return string.Join(
            ' ',
            result.GetProperty("content").EnumerateArray()
                .Select(block => block.TryGetProperty("text", out var text) ? text.GetString() : null)
                .OfType<string>());
    }

    private static async Task<int> CountTasksAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return await db.CaseTasks.AsNoTracking().CountAsync(row => row.CaseId == caseId);
    }
}
