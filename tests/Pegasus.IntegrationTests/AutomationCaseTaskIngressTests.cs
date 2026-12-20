using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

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
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await AutomationCaseLifecycleIngressTests.SeedEngineerAsync(mcpFactory, "task-engineer");

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.True(list.GetProperty("canChange").GetBoolean());
            Assert.Empty(list.GetProperty("tasks").EnumerateArray());
            Assert.Contains(
                list.GetProperty("stages").EnumerateArray(),
                stage => stage.GetProperty("stage").GetString() == nameof(CaseLifecycleState.ReportSent));
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // A malformed add claims nothing and leaves the Case where it was.
        foreach (var (rpc, arguments) in new (int, object)[]
        {
            (2, new { caseId, expectedVersion = version, operationKey = "mcp:task-no-text", action = "add" }),
            (3, new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-when", action = "add", description = "x", when = "tomorrow" }),
            (4, new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-stage", action = "add", description = "x", when = "stage", stage = "Held" }),
            (5, new { caseId, expectedVersion = version, operationKey = "mcp:task-no-id", action = "complete" }),
            (6, new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-action", action = "delete" })
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpc, "pegasus_case_task_action", arguments));
            _ = await ReadErrorTextAsync(refused);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        Guid ordinary;
        long ordinaryVersion;
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:task-add-ordinary",
            action = "add",
            description = "Ring the repairer about the parts."
        })))
        {
            var result = await ReadStructuredContentAsync(added);
            var task = result.GetProperty("task");
            Assert.Equal("Open", task.GetProperty("state").GetString());
            ordinary = task.GetProperty("taskId").GetGuid();
            ordinaryVersion = task.GetProperty("version").GetInt64();
            version = result.GetProperty("caseVersion").GetInt64();
        }

        // The same key answers the task it created.
        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId) - 1,
            operationKey = "mcp:task-add-ordinary",
            action = "add",
            description = "Ring the repairer about the parts."
        })))
        {
            Assert.Equal(ordinary, (await ReadStructuredContentAsync(replay)).GetProperty("task").GetProperty("taskId").GetGuid());
        }
        Assert.Equal(1, await CountTasksAsync(mcpFactory, caseId));

        Guid scheduled;
        long scheduledVersion;
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_case_task_action", new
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

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            var tasks = list.GetProperty("tasks").EnumerateArray().ToArray();
            Assert.Equal(2, tasks.Length);
            Assert.Equal("Open", tasks[0].GetProperty("state").GetString());
            Assert.True(tasks[0].GetProperty("canComplete").GetBoolean());
            Assert.Equal("Scheduled", tasks[1].GetProperty("state").GetString());
            Assert.False(tasks[1].GetProperty("canComplete").GetBoolean());
            Assert.True(tasks[1].GetProperty("canCancel").GetBoolean());
            Assert.Contains(
                list.GetProperty("assigneeChoices").EnumerateArray(),
                choice => choice.GetProperty("staffId").GetGuid() == engineerId);
        }

        // A Scheduled task is not open yet: complete is refused. A stale task version is refused.
        using (var early = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-complete-early", action = "complete",
            taskId = scheduled, expectedTaskVersion = scheduledVersion
        })))
        {
            Assert.Contains("open", await ReadErrorTextAsync(early), StringComparison.OrdinalIgnoreCase);
        }
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-stale", action = "assign",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion + 5, assigneeId = engineerId
        })))
        {
            _ = await ReadErrorTextAsync(stale);
        }
        using (var nobody = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-nobody", action = "assign",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion, assigneeId = Guid.NewGuid()
        })))
        {
            Assert.Contains("does not exist", await ReadErrorTextAsync(nobody), StringComparison.Ordinal);
        }

        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_case_task_action", new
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

        using (var completed = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-complete", action = "complete",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion
        })))
        {
            var result = await ReadStructuredContentAsync(completed);
            Assert.Equal("Completed", result.GetProperty("task").GetProperty("state").GetString());
            version = result.GetProperty("caseVersion").GetInt64();
        }

        using (var cancelled = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-cancel", action = "cancel",
            taskId = scheduled, expectedTaskVersion = scheduledVersion
        })))
        {
            Assert.Equal("Cancelled", (await ReadStructuredContentAsync(cancelled)).GetProperty("task").GetProperty("state").GetString());
        }

        // The page's fixed reasons are the history's reasons, and the acts are the Automation Actor's.
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var events = await db.CaseWorkflowEvents.AsNoTracking()
            .Where(row => row.CaseId == caseId && row.EventType.StartsWith("case_task_"))
            .ToListAsync();
        Assert.Contains(events, row => row.Reason == "Added from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Assigned from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Completed from the Tasks section");
        Assert.Contains(events, row => row.Reason == "Cancelled from the Tasks section");
        Assert.All(events, row => Assert.Equal(nameof(Pegasus.Core.Identity.ActorKind.Automation), row.ActorKind));
    }

    [Fact]
    public async Task AHeldCaseListsItsTasksWithoutActionsAndRefusesAnAct()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.Held)} WHERE CaseId = {caseId}");
        }
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_task_list", new { caseId })))
        {
            Assert.False((await ReadStructuredContentAsync(listed)).GetProperty("canChange").GetBoolean());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-held", action = "add", description = "A held task."
        })))
        {
            _ = await ReadErrorTextAsync(refused);
        }
        Assert.Equal(0, await CountTasksAsync(mcpFactory, caseId));
    }

    private static async Task<int> CountTasksAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return await db.CaseTasks.AsNoTracking().CountAsync(row => row.CaseId == caseId);
    }
}
