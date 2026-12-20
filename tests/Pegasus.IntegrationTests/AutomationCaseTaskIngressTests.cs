using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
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
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var rpc = 0;

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.True(list.GetProperty("canChange").GetBoolean());
            Assert.Empty(list.GetProperty("tasks").EnumerateArray());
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
            (new { caseId, expectedVersion = version, operationKey = "mcp:task-bad-action", action = "delete" }, "The action must be one of: add, assign, complete, cancel.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", arguments));
            Assert.Contains(await RefusalAsync(refused), refusal, StringComparison.Ordinal);
        }

        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
        Assert.Equal(0, await CountTasksAsync(mcpFactory, caseId));

        Guid ordinary;
        long ordinaryVersion;
        const string addKey = "mcp:task-add-ordinary";
        using (var added = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = addKey,
            action = "add",
            description = "Ring the repairer about the parts."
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
        // has moved on and with no lease to claim; other inputs under that key are refused.
        using (var again = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId,
            expectedVersion = version - 2,
            operationKey = addKey,
            action = "add",
            description = "Ring the repairer about the parts."
        })))
        {
            var result = await ReadStructuredContentAsync(again);
            Assert.Equal(ordinary, result.GetProperty("task").GetProperty("taskId").GetGuid());
            Assert.Equal(version - 1, result.GetProperty("caseVersion").GetInt64());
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

        Assert.Equal(2, await CountTasksAsync(mcpFactory, caseId));
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_list", new { caseId })))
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

        // A Scheduled task takes Assign too.
        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-assign-scheduled", action = "assign",
            taskId = scheduled, expectedTaskVersion = scheduledVersion, assigneeId = engineerId
        })))
        {
            var result = await ReadStructuredContentAsync(assigned);
            Assert.Equal(engineerId, result.GetProperty("task").GetProperty("assigneeId").GetGuid());
            scheduledVersion = result.GetProperty("task").GetProperty("version").GetInt64();
            version = result.GetProperty("caseVersion").GetInt64();
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            Assert.All(
                list.GetProperty("tasks").EnumerateArray(),
                task => Assert.StartsWith("task-engineer-", task.GetProperty("assigneeName").GetString(), StringComparison.Ordinal));
        }

        using (var completed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_case_task_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:task-complete", action = "complete",
            taskId = ordinary, expectedTaskVersion = ordinaryVersion
        })))
        {
            var result = await ReadStructuredContentAsync(completed);
            Assert.Equal("Completed", result.GetProperty("task").GetProperty("state").GetString());
            version = result.GetProperty("caseVersion").GetInt64();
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
        await using var scope = mcpFactory.Services.CreateAsyncScope();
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
            Assert.Contains(
                "add is not offered on this Case",
                await RefusalAsync(refused),
                StringComparison.Ordinal);
        }

        Assert.Equal(0, await CountTasksAsync(mcpFactory, caseId));
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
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
