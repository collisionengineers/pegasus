using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.IntegrationTests.Reports;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Tier-4 caller-equivalent evidence for the Automation Actor's Case
/// lifecycle, report and document acts (phase 2): real HTTP against
/// the gated /mcp surface and real LocalDB persistence, each act attributed to
/// the Automation actor and read back through the staff readers.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationCaseLifecycleIngressTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateAuditUsesTheDocumentsGrantForItsReplacementPress(bool documents)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automationFactory = WithAutomationMcp(factory);
        using var host = automationFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerateCaseReport>();
            services.AddSingleton<IGenerateCaseReport, RefusingAuditReportGenerator>();
        }));
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, documents ? "automation.cases automation.documents" : "automation.cases");
        var caseId = await SeedAcceptedCaseAsync(host, caseType: CaseType.InspectionAndAudit);
        var engineerId = await SeedEngineerAsync(host, "audit-grant");
        await SeedConfirmedAssessmentReportAsync(host, caseId);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            workflow.AssignedEngineerId = engineerId;
            workflow.Case.Principal.CourtPartsOmissions = 56; // All three Repairable parts.
            await db.SaveChangesAsync();
        }
        var generator = (RefusingAuditReportGenerator)host.Services.GetRequiredService<IGenerateCaseReport>();
        var expectedVersion = await GetWorkflowVersionAsync(host, caseId);
        using var response = await PostMcpAsync(client, token, ToolCallPayload(710, "pegasus_case_action", new
        {
            caseId, expectedVersion,
            operationKey = "mcp:court-grant", action = "create_audit"
        }));
        var result = await ReadStructuredContentAsync(response);
        Assert.Equal(documents ? "replace" : "stale", result.GetProperty("primaryReport").GetString());
        Assert.Equal(documents ? 1 : 0, generator.Calls);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("primaryReportResult").ValueKind);
        Assert.False(result.TryGetProperty("issuedSessionToken", out _));
        using var retry = await PostMcpAsync(client, token, ToolCallPayload(711, "pegasus_case_action", new
        {
            caseId, expectedVersion, operationKey = "mcp:court-grant", action = "create_audit"
        }));
        if (documents)
        {
            // Its replacement report is not recorded, so the act is not finished and needs its lease.
            Assert.Contains("Refused: no active edit authority is held for this case.",
                await ReadErrorTextAsync(retry), StringComparison.Ordinal);
        }
        else
        {
            var replay = await ReadStructuredContentAsync(retry);
            Assert.True(replay.GetProperty("isReplay").GetBoolean());
            Assert.Equal("stale", replay.GetProperty("primaryReport").GetString());
            Assert.Equal(result.GetProperty("auditWorkId").GetGuid(), replay.GetProperty("auditWorkId").GetGuid());
        }
        Assert.Equal(documents ? 1 : 0, generator.Calls);
        await using var readScope = host.Services.CreateAsyncScope();
        await using var read = await readScope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Null((await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId)).EditLeaseHolder);

        // The first report made since leaves those parts out, so Undo changes it back.
        var auditWorkId = result.GetProperty("auditWorkId").GetGuid();
        var report = await read.Set<CaseReportGenerationEntity>()
            .SingleAsync(item => item.CaseId == caseId && item.WorkId == caseId);
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(report.SnapshotJson)!;
        snapshot["report"]!["omittedCourtParts"] = 7;
        report.SnapshotJson = snapshot.ToJsonString();
        report.State = nameof(CaseReportGenerationState.Confirmed);
        await read.SaveChangesAsync();
        var undoArguments = new
        {
            caseId, expectedVersion = await GetWorkflowVersionAsync(host, caseId), auditWorkId,
            reason = "Created in error", operationKey = "mcp:court-grant-undo", action = "undo_audit"
        };
        using var undo = await PostMcpAsync(client, token, ToolCallPayload(712, "pegasus_case_action", undoArguments));
        var undone = await ReadStructuredContentAsync(undo);
        Assert.Equal(documents ? "replace" : "stale", undone.GetProperty("primaryReport").GetString());
        Assert.Equal(documents ? 2 : 0, generator.Calls);
        Assert.Equal(nameof(CaseReportGenerationState.Stale), await read.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(item => item.Id == report.Id).Select(item => item.State).SingleAsync());

        if (!documents)
        {
            // Finished, with no replacement to record: its repeat brings no lease and claims none.
            Task<long> ClaimsAsync() => read.CaseWorkflows.AsNoTracking().Where(item => item.CaseId == caseId)
                .Select(item => item.EditLeaseGeneration).SingleAsync();
            var claims = await ClaimsAsync();
            using var undoRetry = await PostMcpAsync(client, token, ToolCallPayload(713, "pegasus_case_action", undoArguments));
            var undoReplay = await ReadStructuredContentAsync(undoRetry);
            Assert.True(undoReplay.GetProperty("isReplay").GetBoolean());
            Assert.Equal("stale", undoReplay.GetProperty("primaryReport").GetString());
            Assert.Equal(undone.GetProperty("caseVersion").GetInt64(), undoReplay.GetProperty("caseVersion").GetInt64());
            Assert.Equal(claims, await ClaimsAsync());
        }
    }

    private sealed class RefusingAuditReportGenerator : IGenerateCaseReport
    {
        public int Calls { get; private set; }
        public Task<CaseReportGenerationResult> ExecuteAsync(GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new CaseReportGenerationResult(CaseReportGenerationOutcome.NotReady, null, []));
        }
    }

    [Fact]
    public async Task CreateAuditWithAnExplicitLeaseReportsAndReplaysTheStoredReplacement()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automationFactory = WithAutomationMcp(factory);
        using var host = automationFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerateCaseReport>();
            services.AddSingleton<IGenerateCaseReport, StoredAuditReportGenerator>();
        }));
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, "automation.cases automation.documents");
        var caseId = await SeedAcceptedCaseAsync(host, caseType: CaseType.InspectionAndAudit);
        var engineerId = await SeedEngineerAsync(host, "audit-explicit");
        await SeedConfirmedAssessmentReportAsync(host, caseId);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var workflow = await db.CaseWorkflows.Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            workflow.AssignedEngineerId = engineerId;
            workflow.Case.Principal.CourtPartsOmissions = 56;
            await db.SaveChangesAsync();
        }
        var version = await GetWorkflowVersionAsync(host, caseId);
        var (_, editLeaseToken) = await BeginEditAsync(client, token, caseId, version, 712);
        var generator = (StoredAuditReportGenerator)host.Services.GetRequiredService<IGenerateCaseReport>();
        var arguments = new { caseId, expectedVersion = version, operationKey = "mcp:audit-explicit",
            action = "create_audit", editLeaseToken };
        using var response = await PostMcpAsync(client, token, ToolCallPayload(713, "pegasus_case_action", arguments));
        var first = await ReadStructuredContentAsync(response);
        Assert.Equal("replace", first.GetProperty("primaryReport").GetString());
        Assert.Equal("Stored", first.GetProperty("primaryReportResult").GetString());
        var report = Assert.Single(first.GetProperty("primaryReportDocuments").EnumerateArray(),
            item => item.GetProperty("kind").GetString() == nameof(CaseReportArtifactKind.AssessmentReport));
        Assert.NotEqual(Guid.Empty, report.GetProperty("generationId").GetGuid());
        Assert.Equal("Stored", report.GetProperty("filing").GetString());
        Assert.DoesNotContain(editLeaseToken, first.GetRawText(), StringComparison.Ordinal);
        var calls = generator.Calls;
        using var retry = await PostMcpAsync(client, token, ToolCallPayload(714, "pegasus_case_action", arguments));
        var replay = await ReadStructuredContentAsync(retry);
        Assert.Equal("Stored", replay.GetProperty("primaryReportResult").GetString());
        Assert.DoesNotContain(editLeaseToken, replay.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(calls, generator.Calls);

        // Undone and created again, the first act's retry still answers with
        // its own work, version and state, not the second Audit's.
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var principal = await db.Cases.Where(item => item.Id == caseId).Select(item => item.Principal).SingleAsync();
            principal.CourtPartsOmissions = 0;
            await db.SaveChangesAsync();
        }
        var auditWorkId = first.GetProperty("auditWorkId").GetGuid();
        var undoArguments = new { caseId, expectedVersion = first.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:audit-explicit-undo", action = "undo_audit", reason = "Created in error",
            auditWorkId, editLeaseToken };
        using var undoing = await PostMcpAsync(client, token, ToolCallPayload(715, "pegasus_case_action", undoArguments));
        var undone = await ReadStructuredContentAsync(undoing);
        using var again = await PostMcpAsync(client, token, ToolCallPayload(716, "pegasus_case_action", new { caseId,
            expectedVersion = undone.GetProperty("caseVersion").GetInt64(), operationKey = "mcp:audit-explicit-again",
            action = "create_audit", editLeaseToken }));
        var second = await ReadStructuredContentAsync(again);
        Assert.NotEqual(auditWorkId, second.GetProperty("auditWorkId").GetGuid());
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            (await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId)).State = nameof(CaseLifecycleState.Review);
            await db.SaveChangesAsync();
        }
        using var lateCreate = await PostMcpAsync(client, token, ToolCallPayload(717, "pegasus_case_action", arguments));
        var createdFirst = await ReadStructuredContentAsync(lateCreate);
        using var lateUndo = await PostMcpAsync(client, token, ToolCallPayload(718, "pegasus_case_action", undoArguments));
        foreach (var (committed, retried) in new[] { (first, createdFirst), (undone, await ReadStructuredContentAsync(lateUndo)) })
        {
            Assert.Equal(committed.GetProperty("caseVersion").GetInt64(), retried.GetProperty("caseVersion").GetInt64());
            Assert.Equal(committed.GetProperty("state").GetString(), retried.GetProperty("state").GetString());
        }
        Assert.Equal(auditWorkId, createdFirst.GetProperty("auditWorkId").GetGuid());
        await using var readScope = host.Services.CreateAsyncScope();
        await using var read = await readScope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var workflowAfter = await read.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == caseId);
        Assert.Equal(ClientId, workflowAfter.EditLeaseHolder);
        Assert.Equal(CaseOperationReplay.Hash(editLeaseToken), workflowAfter.EditLeaseTokenHash);
    }

    private sealed class StoredAuditReportGenerator(IDbContextFactory<PegasusDbContext> factory) : IGenerateCaseReport
    {
        public int Calls { get; private set; }
        public async Task<CaseReportGenerationResult> ExecuteAsync(GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.Kind != CaseReportArtifactKind.AssessmentReport)
                return new(CaseReportGenerationOutcome.NotReady, null, []);
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var previous = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
                .SingleAsync(item => item.CaseId == request.CaseId && item.WorkId == request.CaseId, cancellationToken);
            var priorArtifact = await db.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                .SingleAsync(item => item.GenerationId == previous.Id, cancellationToken);
            var generationId = Guid.NewGuid();
            db.Set<CaseReportGenerationEntity>().Add(new()
            {
                Id = generationId, CaseId = request.CaseId, WorkId = request.CaseId,
                CaseVersion = request.ExpectedCaseVersion, SnapshotHash = previous.SnapshotHash,
                SnapshotJson = previous.SnapshotJson, TemplateVersion = previous.TemplateVersion,
                RendererVersion = previous.RendererVersion, State = nameof(CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = DateTimeOffset.UtcNow, Version = 1
            });
            db.Set<GeneratedCaseArtifactEntity>().Add(new()
            {
                Id = Guid.NewGuid(), GenerationId = generationId, Kind = nameof(CaseReportArtifactKind.AssessmentReport),
                State = nameof(CaseReportArtifactStatus.Confirmed), VersionId = priorArtifact.VersionId,
                Sha256 = priorArtifact.Sha256, OperationKey = request.OperationKey
            });
            await db.SaveChangesAsync(cancellationToken);
            var record = await EfCaseReportGenerationStore.LoadRecordAsync(db, request.CaseId, generationId, cancellationToken);
            return new(CaseReportGenerationOutcome.Generated, record, []);
        }
    }
    [Fact]
    public async Task HoldAndReleaseThroughCaseActionAreAttributedToTheAutomationActor()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var before = await StateAsync(mcpFactory, caseId);

        // A malformed call is refused before any lease is claimed.
        using (var noReason = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_action",
            new { caseId, expectedVersion = version, operationKey = "mcp:hold-no-reason", action = "hold" })))
        {
            Assert.Contains("needs a reason", await ReadErrorTextAsync(noReason), StringComparison.Ordinal);
        }
        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_action",
            new { caseId, expectedVersion = version, operationKey = "mcp:delete", action = "delete", reason = "No." })))
        {
            Assert.Contains("The action must be one of", await ReadErrorTextAsync(unknown), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        using var held = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:hold",
            action = "hold",
            reason = "Awaiting the repairer's images.",
        }));
        var heldResult = await ReadStructuredContentAsync(held);
        Assert.Equal("hold", heldResult.GetProperty("action").GetString());
        Assert.Equal(nameof(CaseLifecycleState.Held), heldResult.GetProperty("state").GetString());
        var heldVersion = heldResult.GetProperty("caseVersion").GetInt64();
        Assert.True(heldVersion > version);
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, caseId));

        using var released = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = heldVersion,
            operationKey = "mcp:release-hold",
            action = "release_hold",
            reason = "The images arrived.",
        }));
        var releasedResult = await ReadStructuredContentAsync(released);
        Assert.Equal(before.ToString(), releasedResult.GetProperty("state").GetString());
        Assert.True(releasedResult.GetProperty("caseVersion").GetInt64() > heldVersion);

        using (var repeated = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_case_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:hold", action = "hold",
            reason = "Awaiting the repairer's images."
        })))
        {
            var replay = await ReadStructuredContentAsync(repeated);
            Assert.True(replay.GetProperty("isReplay").GetBoolean());
            Assert.Equal(before.ToString(), replay.GetProperty("state").GetString());
            Assert.Equal(releasedResult.GetProperty("caseVersion").GetInt64(), replay.GetProperty("caseVersion").GetInt64());
        }
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_case_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:hold", action = "hold", reason = "Changed reason."
        })))
            Assert.NotEmpty(await ReadErrorTextAsync(changed));

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var events = await db.CaseWorkflowEvents.AsNoTracking()
            .Where(row => row.CaseId == caseId
                && (row.EventType == "case_held" || row.EventType == "case_hold_released"))
            .ToListAsync();
        Assert.Equal(2, events.Count);
        Assert.All(events, row =>
        {
            Assert.Equal(nameof(ActorKind.Automation), row.ActorKind);
            Assert.Equal(ClientId, row.ActorSubjectId);
        });
        // The one-command lease is released after the act; nothing is left on the Case.
        var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
        Assert.Null(workflow.EditLeaseHolder);
    }

    /// <summary>
    /// close (operator, 15 October 2026): a closure without a reason changes
    /// nothing; with one, the history records the reason and the disposition
    /// under the Automation actor.
    /// </summary>
    [Fact]
    public async Task CloseThroughCaseActionNeedsAReasonAndRecordsItWithTheOutcome()
    {
        const string reason = "The Principal withdrew the instruction.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using (var noReason = await PostMcpAsync(client, token, ToolCallPayload(40, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:close-no-reason",
            action = "close",
            outcome = nameof(CaseClosureOutcome.PrincipalCancelled),
        })))
        {
            Assert.Contains("The close action needs a reason.", await ReadErrorTextAsync(noReason), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        using var closed = await PostMcpAsync(client, token, ToolCallPayload(41, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:close",
            action = "close",
            outcome = nameof(CaseClosureOutcome.PrincipalCancelled),
            reason,
        }));
        var closedResult = await ReadStructuredContentAsync(closed);
        Assert.Equal(nameof(CaseLifecycleState.PrincipalCancelled), closedResult.GetProperty("state").GetString());
        var closeRequest = new
        {
            caseId, expectedVersion = version, operationKey = "mcp:close", action = "close",
            outcome = nameof(CaseClosureOutcome.PrincipalCancelled), reason
        };
        using (var repeated = await PostMcpAsync(client, token, ToolCallPayload(42, "pegasus_case_action", closeRequest)))
            Assert.True((await ReadStructuredContentAsync(repeated)).GetProperty("isReplay").GetBoolean());
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(44, "pegasus_case_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:close", action = "close",
            outcome = nameof(CaseClosureOutcome.PrincipalCancelled), reason = "Changed reason."
        })))
            Assert.NotEmpty(await ReadErrorTextAsync(changed));

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var closure = await db.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId && row.EventType == "case_closed_PrincipalCancelled");
        Assert.Equal(reason, closure.Reason);
        Assert.Equal(nameof(ActorKind.Automation), closure.ActorKind);
        Assert.Equal(ClientId, closure.ActorSubjectId);
        var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
        Assert.Equal(nameof(CaseClosureOutcome.PrincipalCancelled), workflow.ClosureOutcome);
        var reopenRequest = new
        {
            caseId, expectedVersion = closedResult.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:case-reopen", action = "reopen", destination = "NotReady", reason = "Reopen the case."
        };
        using (var firstReopen = await PostMcpAsync(client, token, ToolCallPayload(45, "pegasus_case_action", reopenRequest)))
            Assert.False((await ReadStructuredContentAsync(firstReopen)).GetProperty("isReplay").GetBoolean());
        using (var reopenReplay = await PostMcpAsync(client, token, ToolCallPayload(46, "pegasus_case_action", reopenRequest)))
            Assert.True((await ReadStructuredContentAsync(reopenReplay)).GetProperty("isReplay").GetBoolean());
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {caseId}");
        using (var changedState = await PostMcpAsync(client, token, ToolCallPayload(43, "pegasus_case_action", closeRequest)))
            Assert.Contains("A case can be closed only before its report is sent.", await ReadErrorTextAsync(changedState), StringComparison.Ordinal);
    }

    /// <summary>
    /// A rejected close through the Automation MCP writes no "Rejection e-mail
    /// not sent" line: no tick or dialogue exists there (operator, 10 December
    /// 2026, staff routes only).
    /// </summary>
    [Fact]
    public async Task CloseAsRejectedThroughCaseActionRecordsNoNotSentLine()
    {
        const string reason = "The Principal withdrew the instruction.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var closed = await PostMcpAsync(client, token, ToolCallPayload(42, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:close-rejected",
            action = "close",
            outcome = nameof(CaseClosureOutcome.CollisionEngineersRejected),
            reason,
        }));
        var closedResult = await ReadStructuredContentAsync(closed);
        Assert.Equal(nameof(CaseLifecycleState.CollisionEngineersRejected), closedResult.GetProperty("state").GetString());

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.False(await db.CaseWorkflowEvents.AsNoTracking()
            .AnyAsync(row => row.CaseId == caseId
                && row.EventType == CaseRejectionEmailPolicy.NotSentEventType));
    }

    /// <summary>
    /// pegasus_case_query (operator, 27 October 2026): Automation opens a query
    /// on a Report sent Case with the channel it came by and its details, and
    /// marks that query done, each through the same Core command as staff and
    /// attributed to the Automation actor. The result carries whether a query
    /// is still open.
    /// </summary>
    [Fact]
    public async Task LogAndResolveQueryThroughCaseActionAreAttributedToTheAutomationActor()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await using (var seedScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var seedDb = await seedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await seedDb.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {caseId}");
        }
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        // A malformed log_query claims nothing.
        using (var noChannel = await PostMcpAsync(client, token, ToolCallPayload(31, "pegasus_case_query",
            new { caseId, operationKey = "mcp:log-no-channel", action = "open" })))
        {
            Assert.Contains("open needs channel", await ReadErrorTextAsync(noChannel), StringComparison.Ordinal);
        }
        using (var noCategory = await PostMcpAsync(client, token, ToolCallPayload(310, "pegasus_case_query",
            new { caseId, operationKey = "mcp:log-no-category", action = "open", channel = "Phone" })))
        {
            Assert.Contains("categoryType is required", await ReadErrorTextAsync(noCategory), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        using var logged = await PostMcpAsync(client, token, ToolCallPayload(32, "pegasus_case_query", new
        {
            caseId,
            operationKey = "mcp:log-query",
            action = "open",
            channel = "Phone",
            categoryType = "TpiQuery",
            category = "RepairCosts",
            details = "The handler rang about the labour rate.",
        }));
        var loggedResult = await ReadStructuredContentAsync(logged);
        Assert.Equal("open", loggedResult.GetProperty("action").GetString());
        Assert.True(loggedResult.GetProperty("hasOpenQuery").GetBoolean());
        Assert.Equal("TpiQuery", loggedResult.GetProperty("categoryType").GetString());
        Assert.Equal("RepairCosts", loggedResult.GetProperty("category").GetString());
        var loggedVersion = loggedResult.GetProperty("caseVersion").GetInt64();
        Assert.True(loggedVersion > version);

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var query = await db.CaseQueries.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(nameof(CaseQuerySource.Staff), query.Source);
            Assert.Equal(nameof(CaseQueryChannel.Phone), query.Channel);
            Assert.Equal(nameof(CaseQueryCategoryType.TpiQuery), query.CategoryType);
            Assert.Equal(nameof(CaseQueryCategory.RepairCosts), query.Category);
            Assert.Equal("The handler rang about the labour rate.", query.Details);
            Assert.Equal(nameof(ActorKind.Automation), query.RaisedByKind);
            Assert.Equal(ClientId, query.RaisedBySubjectId);
            Assert.Null(query.ClosedAtUtc);
            Assert.True((await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).HasOpenQuery);
        }

        using var recategorised = await PostMcpAsync(client, token, ToolCallPayload(325, "pegasus_case_query", new
        {
            queryId = loggedResult.GetProperty("queryId").GetGuid(),
            operationKey = "mcp:change-query-cat",
            action = "change_category",
            categoryType = "ClientQuery",
            category = "Pav",
        }));
        var recatResult = await ReadStructuredContentAsync(recategorised);
        Assert.Equal("change_category", recatResult.GetProperty("action").GetString());
        Assert.Equal("ClientQuery", recatResult.GetProperty("categoryType").GetString());
        Assert.Equal("Pav", recatResult.GetProperty("category").GetString());

        using var resolved = await PostMcpAsync(client, token, ToolCallPayload(33, "pegasus_case_query", new
        {
            queryId = loggedResult.GetProperty("queryId").GetGuid(),
            operationKey = "mcp:mark-query-done",
            action = "mark_done",
        }));
        var resolvedResult = await ReadStructuredContentAsync(resolved);
        Assert.Equal("mark_done", resolvedResult.GetProperty("action").GetString());
        Assert.False(resolvedResult.GetProperty("hasOpenQuery").GetBoolean());
        Assert.True(resolvedResult.GetProperty("caseVersion").GetInt64() > loggedVersion);

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var query = await db.CaseQueries.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(nameof(CaseQueryClosure.Resolved), query.ClosedAs);
            Assert.Equal(nameof(ActorKind.Automation), query.ClosedByKind);
            Assert.Equal(ClientId, query.ClosedBySubjectId);
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.False(workflow.HasOpenQuery);
            Assert.Null(workflow.EditLeaseHolder);
            var events = await db.CaseWorkflowEvents.AsNoTracking()
                .Where(row => row.CaseId == caseId
                    && (row.EventType == "case_query_logged" || row.EventType == "case_query_resolved"))
                .ToListAsync();
            Assert.Equal(2, events.Count);
            Assert.All(events, row => Assert.Equal(nameof(ActorKind.Automation), row.ActorKind));
        }
    }

    /// <summary>
    /// pegasus_case_query reopen: a Done query opens again. A withdrawn query is refused.
    /// </summary>
    [Fact]
    public async Task ReopenThroughCaseQueryOpensADoneQueryAndRefusesAWithdrawnOne()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await using (var seedScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var seedDb = await seedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await seedDb.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {caseId}");
        }
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using var logged = await PostMcpAsync(client, token, ToolCallPayload(51, "pegasus_case_query", new
        {
            caseId,
            operationKey = "mcp:reopen-open",
            action = "open",
            channel = "Email",
            categoryType = "Miscellaneous",
            details = "Asked for the labour rate."
        }));
        var queryId = (await ReadStructuredContentAsync(logged)).GetProperty("queryId").GetGuid();
        using var done = await PostMcpAsync(client, token, ToolCallPayload(52, "pegasus_case_query", new
        {
            queryId,
            operationKey = "mcp:reopen-done",
            action = "mark_done"
        }));
        Assert.False((await ReadStructuredContentAsync(done)).GetProperty("hasOpenQuery").GetBoolean());

        using var reopened = await PostMcpAsync(client, token, ToolCallPayload(53, "pegasus_case_query", new
        {
            queryId,
            operationKey = "mcp:reopen",
            action = "reopen"
        }));
        var reopenedResult = await ReadStructuredContentAsync(reopened);
        Assert.Equal("reopen", reopenedResult.GetProperty("action").GetString());
        Assert.True(reopenedResult.GetProperty("hasOpenQuery").GetBoolean());

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var query = await db.CaseQueries.AsNoTracking().SingleAsync(row => row.Id == queryId);
            Assert.Null(query.ClosedAtUtc);
            Assert.Null(query.ClosedAs);
            Assert.Contains(
                "case_query_reopened",
                await db.CaseWorkflowEvents.AsNoTracking()
                    .Where(row => row.CaseId == caseId)
                    .Select(row => row.EventType)
                    .ToListAsync());
        }

        var withdrawnId = Guid.NewGuid();
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            db.CaseQueries.Add(new()
            {
                Id = withdrawnId,
                CaseId = caseId,
                Source = nameof(CaseQuerySource.Staff),
                Channel = nameof(CaseQueryChannel.Phone),
                Details = "Withdrawn.",
                CategoryType = nameof(CaseQueryCategoryType.Miscellaneous),
                RaisedAtUtc = DateTimeOffset.UtcNow,
                RaisedByKind = nameof(ActorKind.Staff),
                RaisedBySubjectId = Guid.NewGuid().ToString("D"),
                RaisedOperationKey = $"withdrawn:{withdrawnId:N}",
                ClosedAs = nameof(CaseQueryClosure.Withdrawn),
                ClosedAtUtc = DateTimeOffset.UtcNow,
                ClosedByKind = nameof(ActorKind.Staff),
                ClosedBySubjectId = Guid.NewGuid().ToString("D")
            });
            await db.SaveChangesAsync();
        }

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(54, "pegasus_case_query", new
        {
            queryId = withdrawnId,
            operationKey = "mcp:reopen-withdrawn",
            action = "reopen"
        }));
        Assert.Contains("cannot be reopened", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
    }

    /// <summary>
    /// pegasus_case_query assign sets a staff member, then Unassigned when the assignee is omitted.
    /// </summary>
    [Fact]
    public async Task AssignThroughCaseQuerySetsAStaffMemberOrUnassigned()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var engineerId = await SeedEngineerAsync(mcpFactory, "query-assignee");
        await using (var seedScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var seedDb = await seedScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await seedDb.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportSent)} WHERE CaseId = {caseId}");
        }
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using var logged = await PostMcpAsync(client, token, ToolCallPayload(61, "pegasus_case_query", new
        {
            caseId,
            operationKey = "mcp:assign-open",
            action = "open",
            channel = "WhatsApp",
            categoryType = "Miscellaneous",
            details = "Who holds this?"
        }));
        var queryId = (await ReadStructuredContentAsync(logged)).GetProperty("queryId").GetGuid();

        using var assigned = await PostMcpAsync(client, token, ToolCallPayload(62, "pegasus_case_query", new
        {
            queryId,
            operationKey = "mcp:assign",
            action = "assign",
            assigneeStaffId = engineerId
        }));
        Assert.Equal("assign", (await ReadStructuredContentAsync(assigned)).GetProperty("action").GetString());

        string? userName;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var query = await db.CaseQueries.AsNoTracking().SingleAsync(row => row.Id == queryId);
            Assert.Equal(engineerId, query.AssigneeStaffId);
            Assert.NotNull(query.AssignedAtUtc);
            userName = await db.Users.AsNoTracking().Where(user => user.Id == engineerId).Select(user => user.UserName).SingleAsync();
            Assert.Equal(
                $"Assigned to {userName}",
                (await db.CaseWorkflowEvents.AsNoTracking()
                    .SingleAsync(row => row.CaseId == caseId && row.EventType == "case_query_assigned")).Reason);
        }

        using var cleared = await PostMcpAsync(client, token, ToolCallPayload(63, "pegasus_case_query", new
        {
            queryId,
            operationKey = "mcp:assign-unassigned",
            action = "assign"
        }));
        Assert.Equal("assign", (await ReadStructuredContentAsync(cleared)).GetProperty("action").GetString());

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var query = await db.CaseQueries.AsNoTracking().SingleAsync(row => row.Id == queryId);
            Assert.Null(query.AssigneeStaffId);
            Assert.Null(query.AssignedAtUtc);
            Assert.Equal(
                "Set to Unassigned",
                (await db.CaseWorkflowEvents.AsNoTracking()
                    .SingleAsync(row => row.CaseId == caseId && row.OperationKey == "mcp:assign-unassigned")).Reason);
        }
    }

    /// <summary>
    /// #1213 (operator, 15 October 2026): an omitted engineerId hands the Case
    /// to Unassigned, With Engineer, and a named one then assigns it there; no
    /// reason is asked, and Core records who it went to.
    /// </summary>
    [Fact]
    public async Task AssignEngineerThroughCaseActionMovesTheCaseToWithEngineer()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var engineerId = await SeedEngineerAsync(mcpFactory, "lifecycle-engineer");
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var unassigned = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_case_action",
            new { caseId, expectedVersion = version, operationKey = "mcp:assign-none", action = "assign_engineer" }));
        var unassignedResult = await ReadStructuredContentAsync(unassigned);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), unassignedResult.GetProperty("state").GetString());

        using var assigned = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = unassignedResult.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:assign",
            action = "assign_engineer",
            engineerId,
        }));
        var result = await ReadStructuredContentAsync(assigned);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), result.GetProperty("state").GetString());

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(caseId, CancellationToken.None);
        Assert.NotNull(workflow);
        Assert.Equal(engineerId, workflow.AssignedEngineerId);
        Assert.Equal(result.GetProperty("caseVersion").GetInt64(), workflow.Version);
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var reasons = await db.CaseWorkflowEvents.AsNoTracking()
            .Where(row => row.CaseId == caseId && row.EventType == "state_ReportPreparation")
            .OrderBy(row => row.AfterVersion)
            .Select(row => row.Reason)
            .ToListAsync();
        Assert.Equal(["Set to Unassigned", $"Assigned to lifecycle-engineer-{engineerId:N}"], reasons);
    }

    /// <summary>
    /// Defect F: a report approval the Automation Actor records reads back
    /// through the workflow store, the Case query store and the report list.
    /// The readers once accepted only a staff identity and threw on it.
    /// </summary>
    [Fact]
    public async Task ReportApprovalRecordedByTheAutomationActorReadsBackAsAutomation()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var engineerId = await SeedEngineerAsync(mcpFactory, "approval-engineer");
        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(20, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:approval-assign",
            action = "assign_engineer",
            engineerId,
        })))
        {
            await ReadStructuredContentAsync(assigned);
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var unknownArtifact = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:approve-unknown",
            action = "record_approval",
            artifactId = Guid.NewGuid(),
            reason = "Reviewed the report.",
        })))
        {
            Assert.Contains("not a report artifact of this work", await ReadErrorTextAsync(unknownArtifact),
                StringComparison.Ordinal);
        }

        var lease = await BeginEditAsync(client, token, caseId, version, rpcId: 22);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("automation approved report")));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IRecordCaseReportApproval>().ExecuteAsync(
                new(caseId, lease.CaseVersion, ActionActor.Automation(ClientId), "mcp:approve",
                    "Reviewed the report.", lease.LeaseToken,
                    new(Guid.NewGuid(), "automation-report.pdf", sha256)),
                CancellationToken.None);

            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(caseId, CancellationToken.None);
            Assert.NotNull(workflow);
            var recorded = workflow.ReportApproval;
            Assert.NotNull(recorded);
            Assert.Equal(ActorKind.Automation, recorded.ApprovedBy.Kind);
            Assert.Equal(ClientId, recorded.ApprovedBy.SubjectId);

            var header = await scope.ServiceProvider.GetRequiredService<IGetCaseHeader>()
                .ExecuteAsync(new(caseId, ActionActor.Automation(ClientId)), CancellationToken.None);
            Assert.NotNull(header);
            var headerApproval = header.Workflow.ReportApproval;
            Assert.NotNull(headerApproval);
            Assert.Equal(ActorKind.Automation, headerApproval.ApprovedBy.Kind);
        }

        using var listed = await PostMcpAsync(client, token, ToolCallPayload(23, "pegasus_report_list", new { caseId }));
        var list = await ReadStructuredContentAsync(listed);
        var approval = list.GetProperty("approval");
        Assert.Equal(JsonValueKind.Object, approval.ValueKind);
        Assert.Equal(nameof(ActorKind.Automation), approval.GetProperty("approvedByKind").GetString());
        Assert.Equal(ClientId, approval.GetProperty("approvedBy").GetString());
        Assert.Equal(sha256, approval.GetProperty("artifactSha256").GetString());
    }

    [Fact]
    public async Task ReportMarkActionRequiresEmailMailboxAndReplaysItsOriginalGenerationForTheAutomationActor()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await SeedEngineerAsync(mcpFactory, "mark-report-engineer");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId} WHERE CaseId = {caseId}");
            // Two after-send tasks, each of which moves the Case version on
            // past the mark's own event.
            var principalId = await db.Cases.Where(item => item.Id == caseId)
                .Select(item => item.PrincipalId).SingleAsync();
            var principal = await db.Principals.SingleAsync(item => item.Id == principalId);
            principal.ReportSendingRulesJson = EfOrganizationAdministration.ToReportSendingJson(
                new PrincipalReportSendingRules(
                    [
                        new(ReportSendingActionKind.Task, Text: "First after-send task."),
                        new(ReportSendingActionKind.Task, Text: "Second after-send task.")
                    ],
                    []));
            await db.SaveChangesAsync();
        }

        var generationId = await SeedConfirmedAssessmentReportAsync(mcpFactory, caseId);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(69, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version + 1,
            operationKey = "mcp:mark-report-stale-version",
            action = "mark_report_sent",
            work = "current",
            generationId,
            channel = "WhatsApp"
        })))
        {
            _ = await ReadErrorTextAsync(stale);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        var editor = ActionActor.Staff(engineerId, [StaffRole.Engineer]);
        CaseEditLease heldLease;
        await using (var leaseScope = mcpFactory.Services.CreateAsyncScope())
        {
            heldLease = await leaseScope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, version, editor, "test:hold-mark-report"), CancellationToken.None);
        }
        try
        {
            using var held = await PostMcpAsync(client, token, ToolCallPayload(68, "pegasus_report_action", new
            {
                caseId,
                expectedVersion = version,
                operationKey = "mcp:mark-report-held-lease",
                action = "mark_report_sent",
                work = "current",
                generationId,
                channel = "WhatsApp"
            }));
            _ = await ReadErrorTextAsync(held);
            Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
        }
        finally
        {
            await using var leaseScope = mcpFactory.Services.CreateAsyncScope();
            await leaseScope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ReleaseAsync(
                new(caseId, editor, "test:release-mark-report", heldLease.Token), CancellationToken.None);
        }

        using (var missingMailbox = await PostMcpAsync(client, token, ToolCallPayload(70, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-missing-mailbox",
            action = "mark_report_sent",
            work = "current",
            generationId,
            channel = "E-mail"
        })))
        {
            Assert.Contains("A From mailbox is required.", await ReadErrorTextAsync(missingMailbox), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
        await using (var refusalScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await refusalScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.False(await db.CaseEditLeaseOperations.AnyAsync(item =>
                item.CaseId == caseId && item.OperationKey == "mcp:mark-report-missing-mailbox:lease"));
        }
        using (var emptyEvidence = await PostMcpAsync(client, token, ToolCallPayload(71, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-empty-evidence",
            action = "mark_report_sent",
            work = "current",
            channel = "E-mail",
            fromMailboxId = Guid.NewGuid(),
            evidenceId = Guid.Empty
        })))
        {
            Assert.Contains("A detected e-mail identity must be stable.", await ReadErrorTextAsync(emptyEvidence), StringComparison.Ordinal);
        }
        await using (var refusalScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await refusalScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.False(await db.CaseEditLeaseOperations.AnyAsync(item =>
                item.CaseId == caseId && item.OperationKey == "mcp:mark-report-empty-evidence:lease"));
        }

        using var marked = await PostMcpAsync(client, token, ToolCallPayload(72, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            channel = "WhatsApp"
        }));
        var mark = await ReadStructuredContentAsync(marked);
        Assert.Equal("mark_report_sent", mark.GetProperty("action").GetString());
        Assert.Equal(generationId, mark.GetProperty("generationId").GetGuid());
        Assert.Empty(mark.GetProperty("artifacts").EnumerateArray());
        Assert.False(mark.GetProperty("isReplay").GetBoolean());
        var originalMarkContent = WithoutIsReplay(mark);
        var markedVersion = mark.GetProperty("caseVersion").GetInt64();
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), mark.GetProperty("state").GetString());
        Guid declarationIdAfterMark;
        DateTimeOffset markedAtUtc;
        Guid[] tasksAfterMark;
        await using (var taskScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await taskScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var markedDeclaration = await db.CaseDeclaredReportSends.AsNoTracking()
                .SingleAsync(item => item.WorkId == caseId);
            declarationIdAfterMark = markedDeclaration.Id;
            markedAtUtc = markedDeclaration.MarkedAtUtc;
            tasksAfterMark = await db.CaseTasks.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => item.Id)
                .ToArrayAsync();
            tasksAfterMark = tasksAfterMark.Order().ToArray();
            Assert.Equal(2, tasksAfterMark.Length);
            // The reply carries the version the call committed, after its tasks.
            Assert.Equal(version + 3, markedVersion);
            Assert.Equal(markedVersion, (await db.CaseWorkflows.AsNoTracking()
                .SingleAsync(item => item.CaseId == caseId)).Version);
            db.Set<GeneratedCaseArtifactEntity>().Add(new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(),
                GenerationId = generationId,
                Kind = nameof(CaseReportArtifactKind.ImagePack),
                State = nameof(CaseReportArtifactStatus.Pending),
                OperationKey = $"mcp-mark-image-pack:{generationId:N}"
            });
            await db.SaveChangesAsync();
        }
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(78, "pegasus_report_list", new { caseId })))
        {
            var list = await ReadStructuredContentAsync(listed);
            var originalGeneration = list.GetProperty("generations").EnumerateArray()
                .Single(item => item.GetProperty("generationId").GetGuid() == generationId);
            Assert.Equal(2, originalGeneration.GetProperty("artifacts").GetArrayLength());
            var declaredSend = list.GetProperty("declaredSend");
            Assert.Equal(nameof(ReportSendChannel.WhatsApp), declaredSend.GetProperty("channel").GetString());
            Assert.Equal(markedAtUtc, declaredSend.GetProperty("markedAtUtc").GetDateTimeOffset());
        }

        var laterGenerationId = await SeedConfirmedAssessmentReportAsync(mcpFactory, caseId, documentOrdinal: 2);
        await SupersedeReportGenerationAsync(mcpFactory, generationId, laterGenerationId);
        Assert.NotEqual(generationId, laterGenerationId);
        var claims = await LeaseClaimsAsync();
        using var replay = await PostMcpAsync(client, token, ToolCallPayload(73, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            channel = "WhatsApp"
        }));
        var replayed = await ReadStructuredContentAsync(replay);
        Assert.True(replayed.GetProperty("isReplay").GetBoolean());
        Assert.Equal(originalMarkContent, WithoutIsReplay(replayed));
        Assert.Equal(claims, await LeaseClaimsAsync());
        Assert.Empty(replayed.GetProperty("artifacts").EnumerateArray());

        const string crossVerbKey = "mcp:return-after-report-mark";
        CaseWorkflowRecord returned;
        await using (var returnScope = mcpFactory.Services.CreateAsyncScope())
        {
            var returnStore = returnScope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>();
            var returnLease = await returnScope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, markedVersion, editor, "test:claim-return-after-report-mark"),
                CancellationToken.None);
            returned = await new ReturnCaseToEngineer(returnStore).ExecuteAsync(
                new(
                    caseId,
                    markedVersion,
                    editor,
                    crossVerbKey,
                    "The Case needs more report preparation.",
                    returnLease.Token),
                CancellationToken.None);
        }
        Assert.Equal(CaseLifecycleState.ReportPreparation, returned.State);
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, caseId));
        await using (var storeReplayScope = mcpFactory.Services.CreateAsyncScope())
        {
            var lockedReplay = await storeReplayScope.ServiceProvider.GetRequiredService<ICaseWorkflowStore>()
                .MarkReportSentAsync(
                    new(
                        caseId,
                        version,
                        ActionActor.Automation(ClientId),
                        "mcp:mark-report-no-generation",
                        string.Empty,
                        string.Empty,
                        CaseWorkSelector.Current,
                        generationId,
                        ReportSendChannel.WhatsApp),
                    CancellationToken.None);
            Assert.Equal(markedVersion, lockedReplay.Workflow.Version);
            Assert.Equal(CaseLifecycleState.ReportSent, lockedReplay.Workflow.State);
            Assert.Equal(declarationIdAfterMark, lockedReplay.DeclarationId);
            await using var db = await storeReplayScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var tasksAfterLockedReplay = await db.CaseTasks.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => item.Id)
                .ToArrayAsync();
            Assert.Equal(tasksAfterMark, tasksAfterLockedReplay.Order().ToArray());
        }
        using (var replayAfterReturn = await PostMcpAsync(client, token, ToolCallPayload(79, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            channel = "WhatsApp"
        })))
        {
            var originalResult = await ReadStructuredContentAsync(replayAfterReturn);
            Assert.Equal("Recorded", originalResult.GetProperty("outcome").GetString());
            Assert.Equal(markedVersion, originalResult.GetProperty("caseVersion").GetInt64());
            Assert.Equal(nameof(CaseLifecycleState.ReportSent), originalResult.GetProperty("state").GetString());
            Assert.Equal(generationId, originalResult.GetProperty("generationId").GetGuid());
            Assert.True(originalResult.GetProperty("isReplay").GetBoolean());
            Assert.Equal(originalMarkContent, WithoutIsReplay(originalResult));
        }

        using (var changedGeneration = await PostMcpAsync(client, token, ToolCallPayload(74, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            generationId = laterGenerationId,
            channel = "WhatsApp"
        })))
        {
            Assert.Contains("already applied to case", await ReadErrorTextAsync(changedGeneration), StringComparison.Ordinal);
        }
        using (var unknownGeneration = await PostMcpAsync(client, token, ToolCallPayload(76, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            generationId = Guid.NewGuid(),
            channel = "WhatsApp"
        })))
        {
            Assert.Contains("already applied to case", await ReadErrorTextAsync(unknownGeneration), StringComparison.Ordinal);
        }
        using (var emptyGeneration = await PostMcpAsync(client, token, ToolCallPayload(77, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:mark-report-no-generation",
            action = "mark_report_sent",
            work = "current",
            generationId = Guid.Empty,
            channel = "WhatsApp"
        })))
        {
            Assert.Contains("Generate and confirm the report before marking it sent.", await ReadErrorTextAsync(emptyGeneration), StringComparison.Ordinal);
        }

        await using (var collisionScope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await collisionScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var returnEvent = await db.CaseWorkflowEvents.SingleAsync(item => item.OperationKey == crossVerbKey);
            returnEvent.ResultJson = "not json";
            await db.SaveChangesAsync();
        }
        using (var crossVerb = await PostMcpAsync(client, token, ToolCallPayload(75, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = crossVerbKey,
            action = "mark_report_sent",
            work = "current",
            generationId,
            channel = "WhatsApp"
        })))
        {
            Assert.Contains("already applied to case", await ReadErrorTextAsync(crossVerb), StringComparison.Ordinal);
        }

        await using var verifyScope = mcpFactory.Services.CreateAsyncScope();
        await using var verify = await verifyScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var declaration = await verify.CaseDeclaredReportSends.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(declarationIdAfterMark, declaration.Id);
        Assert.Equal(generationId, declaration.GenerationId);
        Assert.Equal(nameof(ActorKind.Automation), declaration.MarkedByKind);
        Assert.Equal(ClientId, declaration.MarkedBySubjectId);
        var tasksAfterReplays = await verify.CaseTasks.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.Id)
            .ToArrayAsync();
        Assert.Equal(tasksAfterMark, tasksAfterReplays.Order().ToArray());

        async Task<long> LeaseClaimsAsync()
        {
            await using var claimScope = mcpFactory.Services.CreateAsyncScope();
            await using var db = await claimScope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            return await db.CaseWorkflows.AsNoTracking().Where(item => item.CaseId == caseId)
                .Select(item => item.EditLeaseGeneration).SingleAsync();
        }

        static string WithoutIsReplay(JsonElement answer)
        {
            var content = JsonNode.Parse(answer.GetRawText())!.AsObject();
            content.Remove("isReplay");
            return content.ToJsonString();
        }
    }

    [Fact]
    public async Task MarkReportSentPagePostRefusesEmailWithoutFromMailbox()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var caseId = await SeedAcceptedCaseAsync(factory);
        var engineerId = await SeedEngineerAsync(factory, "mark-report-page-engineer");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId} WHERE CaseId = {caseId}");
        }
        var generationId = await SeedConfirmedAssessmentReportAsync(factory, caseId);

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
            BaseAddress = new Uri("https://localhost")
        });
        var html = await CaseWebTestSupport.GetHtmlAsync(client, $"/Cases/{caseId:D}");
        var version = await GetWorkflowVersionAsync(factory, caseId);
        using var posted = await client.PostAsync(
            $"/Cases/{caseId:D}/Tasks?handler=MarkReportSent",
            CaseWebTestSupport.Form(
                CaseWebTestSupport.AntiforgeryValue(html),
                ("id", caseId.ToString("D")),
                ("generationId", generationId.ToString("D")),
                ("channel", "E-mail"),
                ("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("operationKey", "page:mark-report-missing-mailbox"),
                ("view", "inspection")));

        Assert.Equal(System.Net.HttpStatusCode.Redirect, posted.StatusCode);
        Assert.Equal($"/Cases/{caseId:D}?section=report&view=inspection", posted.Headers.Location?.OriginalString);
        var redirected = await CaseWebTestSupport.GetHtmlAsync(client, posted.Headers.Location!.OriginalString!);
        Assert.Contains("A From mailbox is required.", redirected, StringComparison.Ordinal);

        using var marked = await client.PostAsync(
            $"/Cases/{caseId:D}/Tasks?handler=MarkReportSent",
            CaseWebTestSupport.Form(
                CaseWebTestSupport.AntiforgeryValue(redirected),
                ("id", caseId.ToString("D")),
                ("generationId", generationId.ToString("D")),
                ("channel", "WhatsApp"),
                ("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("operationKey", "page:mark-report-whatsapp"),
                ("view", "inspection")));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, marked.StatusCode);
        var markedPage = await CaseWebTestSupport.GetHtmlAsync(client, marked.Headers.Location!.OriginalString!);
        Assert.Contains("Report marked sent by WhatsApp.", markedPage, StringComparison.Ordinal);

        await using var verifyScope = factory.Services.CreateAsyncScope();
        await using var verify = await verifyScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var declaration = await verify.CaseDeclaredReportSends.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(generationId, declaration.GenerationId);
        Assert.Equal(nameof(ReportSendChannel.WhatsApp), declaration.Channel);
        Assert.Equal(CaseLifecycleState.ReportSent, await StateAsync(factory, caseId));
    }

    internal static async Task<Guid> CreatePairedCaseAsync(
        WebApplicationFactory<Program> mcpFactory, HttpClient client, string token, CaseType caseType)
    {
        var caseId = await SeedAcceptedCaseAsync(
            mcpFactory,
            caseType: caseType,
            principalAuditWorkflowCode: caseType == CaseType.Audit
                ? PrincipalAuditWorkflowPolicy.OriginalEngineerReportCode
                : null);
        var engineerId = await SeedEngineerAsync(mcpFactory, "two-report-engineer");
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId} WHERE CaseId = {caseId}");
        using (var created = await PostMcpAsync(client, token, ToolCallPayload(24, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:two-report-create-audit",
            action = "create_audit",
        })))
        {
            await ReadStructuredContentAsync(created);
        }

        return caseId;
    }

    [Theory]
    [InlineData(CaseType.InspectionAndAudit, "inspection")]
    [InlineData(CaseType.Audit, "primary")]
    public async Task ConnectorEditsTheFirstWorkAndDefaultsToTheCreatedAudit(CaseType caseType, string work)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await CreatePairedCaseAsync(mcpFactory, client, token, caseType);
        var rpcId = 25;
        async Task<JsonElement> CallAsync(string tool, object args)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId++, tool, args));
            return await ReadStructuredContentAsync(response);
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var wrongWork = work == "inspection" ? "primary" : "inspection";
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId++, "pegasus_case_update_details", new
        {
            caseId, work = wrongWork, expectedVersion = version, operationKey = "mcp:wrong-work", claimNumber = "Wrong"
        })))
        {
            using var result = await ReadJsonRpcAsync(refused);
            Assert.Contains($"The work must be current or {work}.", result.RootElement.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        var first = await CallAsync("pegasus_estimate_save", new
        {
            caseId, work, expectedVersion = version, operationKey = "mcp:first-spec",
            reason = "Price the first report.", name = "First spec",
            lines = new[] { new { type = "new_part", description = "Bumper", price = 100 } }
        });
        var estimateId = first.GetProperty("estimate").GetProperty("estimateId").GetGuid();
        var audit = await CallAsync("pegasus_estimate_save", new
        {
            caseId, expectedVersion = first.GetProperty("caseVersion").GetInt64(), operationKey = "mcp:audit-spec",
            reason = "Price the Audit.", name = "Audit spec",
            lines = new[] { new { type = "new_part", description = "Bonnet", price = 200 } }
        });
        var firstList = await CallAsync("pegasus_estimate_list", new { caseId, work });
        var auditList = await CallAsync("pegasus_estimate_list", new { caseId });
        Assert.Equal(estimateId, Assert.Single(firstList.GetProperty("estimates").EnumerateArray()).GetProperty("estimateId").GetGuid());
        Assert.Equal("Audit spec", Assert.Single(auditList.GetProperty("estimates").EnumerateArray()).GetProperty("name").GetString());
        var read = await CallAsync("pegasus_estimate_get", new { caseId, work, estimateId });
        Assert.Equal("First spec", read.GetProperty("estimate").GetProperty("name").GetString());

        var duplicate = await CallAsync("pegasus_estimate_act", new
        {
            caseId, work, estimateId, action = "duplicate", expectedVersion = audit.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:duplicate-first", reason = "Duplicate the first spec."
        });
        Assert.NotEqual(estimateId, duplicate.GetProperty("estimate").GetProperty("estimateId").GetGuid());

        var assessment = await CallAsync("pegasus_assessment_update", new
        {
            caseId, work, expectedVersion = duplicate.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:first-recovery", reason = "Record recovery on the first report.",
            fields = new Dictionary<string, string> { [AssessmentVocabulary.CostRecoveryCharge] = "120" }
        });
        static string? Recovery(JsonElement result) => result.GetProperty("fields").EnumerateArray()
            .Where(field => field.GetProperty("path").GetString() == AssessmentVocabulary.CostRecoveryCharge)
            .Select(field => field.GetProperty("value").GetString()).SingleOrDefault();
        Assert.Equal("120.00", Recovery(assessment));

        // A partial edit of Inspection must keep the other values on this work.
        var details = await CallAsync("pegasus_case_update_details", new
        {
            caseId, work, expectedVersion = assessment.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:first-details", storageLocation = "First garage", receivedDate = "2026-11-03"
        });
        Assert.Equal("120.00", Recovery(await CallAsync("pegasus_assessment_get", new { caseId, work })));
        Assert.Null(Recovery(await CallAsync("pegasus_assessment_get", new { caseId })));
        var firstCase = await CallAsync("pegasus_case_get", new { caseId, work });
        var auditCase = await CallAsync("pegasus_case_get", new { caseId });
        // Once the Audit exists the earlier report's work only reads the Instruction date.
        Assert.NotEqual("2026-11-03", auditCase.GetProperty("details").GetProperty("receivedDate").GetString());
        Assert.Equal("First garage", firstCase.GetProperty("details").GetProperty("storageLocation").GetString());
        Assert.False(auditCase.GetProperty("details").TryGetProperty("storageLocation", out var location)
            && location.GetString() == "First garage");

        var saved = await CallAsync("pegasus_valuation_save", new
        {
            caseId, work, expectedVersion = details.GetProperty("caseVersion").GetInt64(),
            operationKey = "mcp:first-value", reason = "Value the first report.",
            guideCards = new[] { new { source = "Brego", retailValue = 10000m, tradeValue = 8000m, guideMonth = "2026-02" } }
        });
        Assert.Single(saved.GetProperty("valuations").EnumerateArray());
        var firstValues = await CallAsync("pegasus_valuation_list", new { caseId, work });
        var auditValues = await CallAsync("pegasus_valuation_list", new { caseId });
        Assert.Equal(10000m, Assert.Single(firstValues.GetProperty("valuations").EnumerateArray()).GetProperty("retailValue").GetDecimal());
        Assert.Empty(auditValues.GetProperty("valuations").EnumerateArray());
    }

    /// <summary>
    /// A Case with its Audit has two reports, and the first is named by its Case
    /// type's own key. That name reads the first report's Sent evidence and
    /// wording and current reads the Audit's. Unlinking has no work of its own,
    /// so naming the first report is refused and neither report's evidence goes.
    /// </summary>
    [Theory]
    [InlineData(CaseType.InspectionAndAudit, "inspection")]
    [InlineData(CaseType.Audit, "primary")]
    public async Task EachReportKeepsItsOwnSentEvidenceAndWording(CaseType caseType, string firstWork)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automationFactory = WithAutomationMcp(factory);
        using var mcpFactory = automationFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ICaseReportSnapshotSource>();
            services.AddScoped<ICaseReportSnapshotSource>(provider => new ReadyWithStoredWording(
                provider.GetRequiredService<EfAssessmentReportProjectionSource>()));
        }));
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await CreatePairedCaseAsync(mcpFactory, client, token, caseType);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();

        var firstEvidence = Guid.NewGuid();
        var auditEvidence = Guid.NewGuid();
        var auditWorkId = await db.CaseWorks.AsNoTracking()
            .Where(row => row.CaseId == caseId && row.Id != caseId)
            .Select(row => row.Id)
            .SingleAsync();
        db.CaseReportSentEvidence.AddRange(
            LinkedSentEvidence(firstEvidence, caseId),
            LinkedSentEvidence(auditEvidence, caseId));
        db.CaseReportWordings.AddRange(
            Paragraph(caseId, "The first report's paragraph."),
            Paragraph(auditWorkId, "The Audit's paragraph."));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorks SET ReportSentEvidenceId = {firstEvidence} WHERE Id = {caseId}");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = {auditEvidence} WHERE CaseId = {caseId}");
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        foreach (var (work, evidence, paragraph) in new[]
        {
            (firstWork, firstEvidence, "The first report's paragraph."),
            ("current", auditEvidence, "The Audit's paragraph."),
        })
        {
            using (var listed = await PostMcpAsync(client, token, ToolCallPayload(25, "pegasus_report_list", new { caseId, work })))
            {
                var list = await ReadStructuredContentAsync(listed);
                Assert.Equal(work, list.GetProperty("work").GetString());
                Assert.Equal(evidence, list.GetProperty("sentEvidence").GetProperty("evidenceId").GetGuid());
            }
            using var read = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_report_wording_get", new { caseId, work }));
            var wording = await ReadStructuredContentAsync(read);
            Assert.Equal(work, wording.GetProperty("work").GetString());
            var manual = Assert.Single(
                wording.GetProperty("blocks").EnumerateArray(),
                block => block.GetProperty("manual").GetBoolean());
            Assert.Equal(paragraph, manual.GetProperty("text").GetString());
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(27, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:unlink-first",
            action = "unlink_sent_evidence",
            work = firstWork,
            reason = "Linked in error.",
        })))
        {
            Assert.Contains(
                "unlink_sent_evidence acts on the current work only.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
        var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
        Assert.Equal(auditEvidence, workflow.ReportSentEvidenceId);
        Assert.Null(workflow.EditLeaseHolder);
        var first = await db.CaseWorks.AsNoTracking().SingleAsync(row => row.Id == caseId);
        Assert.Equal(firstEvidence, first.ReportSentEvidenceId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoFromAutomationNamesTheActiveAuditAndWaitsForEitherAttachmentToSettle(bool pairedSend)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcp = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcp, caseType: CaseType.InspectionAndAudit);
        using var client = mcp.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await SeedEngineerAsync(mcp, "undo-audit-engineer");
        await using var scope = mcp.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId} WHERE CaseId = {caseId}");

        using var create = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_case_action", new
        {
            caseId, expectedVersion = await GetWorkflowVersionAsync(mcp, caseId),
            operationKey = "mcp:create-before-undo", action = "create_audit"
        }));
        var workId = (await ReadStructuredContentAsync(create)).GetProperty("auditWorkId").GetGuid();
        using var get = await PostMcpAsync(client, token, ToolCallPayload(22, "pegasus_case_get", new { caseId }));
        Assert.Equal(workId, (await ReadStructuredContentAsync(get)).GetProperty("auditWorkId").GetGuid());
        var primary = await SeedInitialReportAsync(mcp, caseId, initial: false);
        var further = await SeedInitialReportAsync(mcp, caseId, initial: false, workId: workId);
        var sends = new EfStaffMailSendStore(scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var command = new StaffMailSendCommand(
            ActionActor.Automation(ClientId), Guid.NewGuid(), 1, StaffMailPurpose.CaseReport,
            pairedSend ? primary : further, 1, StaffMailComposeMode.New, null,
            [new("recipient@example.invalid", null)], [], "Report", "Report", [], "mcp:before-undo",
            SecondReport: pairedSend ? new(further, 1) : null);
        var hash = new string('2', 64);
        var send = await sends.PrepareAsync(command, hash, DateTimeOffset.UtcNow, default);
        var expectedVersion = await GetWorkflowVersionAsync(mcp, caseId);

        Task<HttpResponseMessage> UndoAsync(int id, Guid auditWorkId, string reason) =>
            PostMcpAsync(client, token, ToolCallPayload(id, "pegasus_case_action", new
            {
                caseId, expectedVersion, auditWorkId, reason,
                operationKey = $"mcp:undo-{id}", action = "undo_audit"
            }));

        async Task RefusesAsync(int id, Guid auditWorkId)
        {
            var key = $"mcp:undo-{id}";
            using var refused = await UndoAsync(id, auditWorkId, "Created in error");
            Assert.Contains("The Case changed. Reload it and retry.", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
            Assert.Equal(expectedVersion, await GetWorkflowVersionAsync(mcp, caseId));
            Assert.Equal(workId, await CaseWorkScope.CurrentIdAsync(db, caseId, default));
            Assert.False(await db.CaseWorkflowEvents.AsNoTracking().AnyAsync(item =>
                item.CaseId == caseId && item.OperationKey == key));
        }
        await RefusesAsync(23, workId);
        await sends.TransitionAsync(command.Actor.SubjectId, send.Id, send.Version, StaffMailState.Cancelled,
            StaffMailAttemptStage.CreateDraft, null, null, null, null, default);
        await RefusesAsync(24, Guid.NewGuid());
        using (var missing = await UndoAsync(25, workId, "  "))
        {
            Assert.Contains("needs a reason", await ReadErrorTextAsync(missing), StringComparison.Ordinal);
        }
        // A malformed call that brings no lease claims none.
        Task<long> ClaimsAsync() => db.CaseWorkflows.AsNoTracking().Where(item => item.CaseId == caseId)
            .Select(item => item.EditLeaseGeneration).SingleAsync();
        var claims = await ClaimsAsync();
        using (var tooLong = await UndoAsync(27, workId, new string('r', 501)))
        {
            Assert.Contains("cannot exceed 500 characters", await ReadErrorTextAsync(tooLong), StringComparison.Ordinal);
        }
        Assert.Equal(claims, await ClaimsAsync());
        using var undone = await UndoAsync(26, workId, "Created in error");
        Assert.Equal("undo_audit", (await ReadStructuredContentAsync(undone)).GetProperty("action").GetString());
        Assert.Equal(caseId, await CaseWorkScope.CurrentIdAsync(db, caseId, default));

        // Undo won the lock this time. A late preparation cannot dispatch the
        // undone report, even as the second attachment of a primary send.
        var replay = await sends.PrepareAsync(command, hash, DateTimeOffset.UtcNow, default);
        Assert.Equal(StaffMailState.Cancelled, replay.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sends.PrepareAsync(
            command with { OperationKey = "mcp:after-undo" }, hash, DateTimeOffset.UtcNow, default));
        Assert.Equal(nameof(CaseReportGenerationState.Stale), await db.Set<CaseReportGenerationEntity>()
            .Where(item => item.Id == further).Select(item => item.State).SingleAsync());
        Assert.Equal(nameof(CaseReportGenerationState.Confirmed), await db.Set<CaseReportGenerationEntity>()
            .Where(item => item.Id == primary).Select(item => item.State).SingleAsync());
    }

    [Fact]
    public async Task ReportWordingReplaysWithoutLeaseAndRejectsChangedInput()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automation = WithAutomationMcp(factory);
        using var host = automation.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ICaseReportSnapshotSource>();
            services.AddScoped<ICaseReportSnapshotSource>(provider => new ReadyWithStoredWording(
                provider.GetRequiredService<EfAssessmentReportProjectionSource>()));
        }));
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(host, caseId);
        var request = new { caseId, expectedVersion = version, operationKey = "mcp:wording-replay",
            blocks = new[] { new { key = "nature", text = "The vehicle was struck." } } };
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_report_wording_save", request)))
            Assert.False((await ReadStructuredContentAsync(first)).GetProperty("isReplay").GetBoolean());
        using (var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_report_wording_save", request)))
            Assert.True((await ReadStructuredContentAsync(repeat)).GetProperty("isReplay").GetBoolean());
        using var changed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_report_wording_save", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:wording-replay",
            blocks = new[] { new { key = "nature", text = "Changed wording." } }
        }));
        Assert.NotEmpty(await ReadErrorTextAsync(changed));
    }

    private static CaseReportWordingEntity Paragraph(Guid workId, string text) => new()
    {
        Id = Guid.NewGuid(),
        WorkId = workId,
        BlockKey = "manual:which-report",
        Title = "Which report",
        Text = text,
        Order = 1,
        Included = true,
        Manual = true,
        UpdatedBy = ClientId,
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    /// <summary>
    /// The real read of a work's report, made projectable: only the facts a
    /// report needs before it is ready are stood in for, and the wording is
    /// the work's own stored wording.
    /// </summary>
    private sealed class ReadyWithStoredWording(ICaseReportSnapshotSource inner) : ICaseReportSnapshotSource
    {
        public async Task<CaseReportFreezeInputs?> GetAsync(
            Guid caseId,
            ActionActor actor,
            CaseWorkSelector work,
            ReportProjectionReuse? reuse,
            CancellationToken cancellationToken) =>
            await inner.GetAsync(caseId, actor, work, reuse, cancellationToken) is { } read
                ? read with
                {
                    Projection = AssessmentReportDraftWebTests.ReadyInput(caseId) with
                    {
                        Wording = read.Projection.Wording
                    }
                }
                : null;
    }

    private static CaseReportSentEvidenceEntity LinkedSentEvidence(Guid evidenceId, Guid caseId)
    {
        var sentAtUtc = DateTimeOffset.UtcNow.AddDays(-1);
        return new()
        {
            Id = evidenceId,
            CaseId = caseId,
            MailboxIdentity = "instructions@collisionengineers.co.uk",
            SentFolderIdentity = "sent-items",
            ImmutableItemIdentity = $"item-{evidenceId:N}",
            InternetMessageIdentity = $"message-{evidenceId:N}",
            ConversationIdentity = $"conversation-{evidenceId:N}",
            ReplyChainIdentity = $"reply-chain-{evidenceId:N}",
            SourceOccurrenceIdentity = $"occurrence-{evidenceId:N}",
            SourceSha256 = new string('d', 64),
            MimeSha256 = new string('e', 64),
            SentAtUtc = sentAtUtc,
            DiscoveredAtUtc = sentAtUtc,
            DiscoveredByKind = nameof(ActorKind.SystemWorker),
            DiscoveredBySubjectId = "approved-mailbox-evidence-ingestion",
            RetentionOperationKey = $"retain-{evidenceId:N}",
            RetentionRequestHash = new string('f', 64),
            LinkedAtUtc = sentAtUtc,
            LinkedByKind = nameof(ActorKind.SystemWorker),
            LinkedBySubjectId = "approved-mailbox-sent-poll",
            LinkedByRolesJson = "[]"
        };
    }

    [Fact]
    public async Task RemovingADocumentReplaysBeforeClaimAndRefusesChangedInput()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var occurrenceId = await SeedImageAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var request = new { caseId, expectedVersion = version, operationKey = "mcp:remove-replay", action = "remove", occurrenceId, reason = "Duplicate." };
        using var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_document_action", request));
        var saved = await ReadStructuredContentAsync(first);
        Assert.False(saved.GetProperty("isReplay").GetBoolean());
        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_document_action", request));
        var replay = await ReadStructuredContentAsync(repeat);
        Assert.True(replay.GetProperty("isReplay").GetBoolean());
        Assert.Equal(saved.GetProperty("caseVersion").GetInt64(), replay.GetProperty("caseVersion").GetInt64());
        using var changed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_document_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:remove-replay", action = "remove", occurrenceId, reason = "Another reason."
        }));
        Assert.NotEmpty(await ReadErrorTextAsync(changed));
    }

    [Fact]
    public async Task ImageTagThroughDocumentActionIsAppliedAndRemovedAsTheAutomationActor()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var occurrenceId = await SeedImageAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var vocabulary = await PostMcpAsync(client, token, ToolCallPayload(30, "pegasus_vocabulary_get", new { })))
        {
            var tags = (await ReadStructuredContentAsync(vocabulary)).GetProperty("imageTags");
            Assert.Contains(
                tags.EnumerateArray(),
                tag => tag.GetProperty("tagId").GetGuid() == ImageTagVocabulary.OverviewId);
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var noTag = await PostMcpAsync(client, token, ToolCallPayload(31, "pegasus_document_action",
            new { caseId, expectedVersion = version, operationKey = "mcp:tag-none", action = "tag", occurrenceId })))
        {
            Assert.Contains("needs tagId", await ReadErrorTextAsync(noTag), StringComparison.Ordinal);
        }

        using var tagged = await PostMcpAsync(client, token, ToolCallPayload(32, "pegasus_document_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:tag-overview",
            action = "tag",
            occurrenceId,
            tagId = ImageTagVocabulary.OverviewId,
        }));
        var taggedResult = await ReadStructuredContentAsync(tagged);
        var taggedVersion = taggedResult.GetProperty("caseVersion").GetInt64();
        Assert.True(taggedVersion > version);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var assignment = await db.Set<DocumentOccurrenceTagEntity>().AsNoTracking()
                .SingleAsync(row => row.OccurrenceId == occurrenceId);
            Assert.Equal(ImageTagVocabulary.OverviewId, assignment.TagId);
            Assert.Equal(nameof(ActorKind.Automation), assignment.AppliedByKind);
            Assert.Equal(ClientId, assignment.AppliedBySubjectId);
        }

        using var untagged = await PostMcpAsync(client, token, ToolCallPayload(33, "pegasus_document_action", new
        {
            caseId,
            expectedVersion = taggedVersion,
            operationKey = "mcp:untag-overview",
            action = "untag",
            occurrenceId,
            tagId = ImageTagVocabulary.OverviewId,
        }));
        await ReadStructuredContentAsync(untagged);
        using (var repeated = await PostMcpAsync(client, token, ToolCallPayload(34, "pegasus_document_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:tag-overview", action = "tag",
            occurrenceId, tagId = ImageTagVocabulary.OverviewId
        })))
            Assert.True((await ReadStructuredContentAsync(repeated)).GetProperty("isReplay").GetBoolean());
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(35, "pegasus_document_action", new
        {
            caseId, expectedVersion = taggedVersion, operationKey = "mcp:tag-overview", action = "tag",
            occurrenceId, tagId = ImageTagVocabulary.OverviewId
        })))
            Assert.NotEmpty(await ReadErrorTextAsync(changed));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.False(await db.Set<DocumentOccurrenceTagEntity>().AnyAsync(row => row.OccurrenceId == occurrenceId));
        }
    }

    /// <summary>
    /// set_type: the tool names the types the
    /// Core lets staff choose, a malformed call claims nothing, and the change
    /// is recorded on the timeline as the Automation actor's under the
    /// one-command lease, which is released.
    /// </summary>
    [Fact]
    public async Task DocumentTypeThroughDocumentActionIsSetAsTheAutomationActor()
    {
        const string reason = "A photograph of the claim form, not of the vehicle.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        var occurrenceId = await SeedImageAsync(mcpFactory, caseId);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        var choosable = DocumentTypePolicy.StaffMayChoose.Select(role => role.ToString()).ToArray();
        var listed = string.Join(", ", choosable[..^1]) + " or " + choosable[^1];
        using (var toolsResponse = await PostMcpAsync(client, token, ToolsListPayload(50)))
        {
            using var tools = await ReadJsonRpcAsync(toolsResponse);
            var documentAction = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == "pegasus_document_action");
            Assert.Contains(listed, documentAction.GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains(
                listed,
                documentAction.GetProperty("inputSchema").GetProperty("properties").GetProperty("semanticRole")
                    .GetProperty("description").GetString(),
                StringComparison.Ordinal);
        }

        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var versionId = await VersionIdAsync(mcpFactory, occurrenceId);
        foreach (var (rpcId, arguments, refusal) in new (int, object, string)[]
        {
            (51, new { caseId, expectedVersion = version, operationKey = "mcp:type-no-reason", action = "set_type",
                occurrenceId, versionId, semanticRole = "Other" }, "The set_type action needs a reason."),
            (52, new { caseId, expectedVersion = version, operationKey = "mcp:type-digit", action = "set_type",
                occurrenceId, versionId, semanticRole = "8", reason }, "The set_type action needs semanticRole"),
            (53, new { caseId, expectedVersion = version, operationKey = "mcp:type-original-source", action = "set_type",
                occurrenceId, versionId, semanticRole = "OriginalSource", reason }, "The set_type action needs semanticRole"),
            (54, new { caseId, expectedVersion = version, operationKey = "mcp:type-no-version", action = "set_type",
                occurrenceId, semanticRole = "Other", reason }, "The set_type action needs versionId."),
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_document_action", arguments));
            Assert.Contains(refusal, await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));

        using var set = await PostMcpAsync(client, token, ToolCallPayload(55, "pegasus_document_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:type-other",
            action = "set_type",
            occurrenceId,
            versionId,
            semanticRole = "Other",
            reason,
        }));
        var result = await ReadStructuredContentAsync(set);
        Assert.Equal("set_type", result.GetProperty("action").GetString());
        Assert.True(result.GetProperty("caseVersion").GetInt64() > version);
        using (var repeated = await PostMcpAsync(client, token, ToolCallPayload(56, "pegasus_document_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:type-other", action = "set_type",
            occurrenceId, versionId, semanticRole = "Other", reason
        })))
            Assert.True((await ReadStructuredContentAsync(repeated)).GetProperty("isReplay").GetBoolean());
        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(57, "pegasus_document_action", new
        {
            caseId, expectedVersion = version, operationKey = "mcp:type-other", action = "set_type",
            occurrenceId, versionId, semanticRole = "Correspondence", reason
        })))
            Assert.NotEmpty(await ReadErrorTextAsync(changed));

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Equal(
            DocumentSemanticRole.Other,
            (await db.Set<DocumentOccurrenceEntity>().AsNoTracking().SingleAsync(row => row.Id == occurrenceId)).SemanticRole);
        var change = await db.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId && row.EventType == "case_document_type_set");
        Assert.Equal(reason, change.Reason);
        Assert.Equal(nameof(ActorKind.Automation), change.ActorKind);
        Assert.Equal(ClientId, change.ActorSubjectId);
        Assert.Null((await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).EditLeaseHolder);
    }

    /// <summary>
    /// The garage authorisation milestone of a Garage authorisation and
    /// invoice Audit, end to end: the Case is Not ready until a confirmed
    /// External estimate is filed, the Engineer marks the garage authorised
    /// with no reason and the Case stays With Engineer for its initial
    /// report. Undo takes a reason. An accepted send of the initial report
    /// holds the Case awaiting the repair invoice, in the sender's name, once;
    /// a failed send holds nothing; and a confirmed Repair invoice releases
    /// the hold back to With Engineer in the act that files it.
    /// </summary>
    [Fact]
    public async Task AGarageAuditIsHeldAfterItsInitialReportUntilItsRepairInvoice()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(
            mcpFactory,
            caseType: CaseType.Audit,
            principalAuditWorkflowCode: PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var engineerId = await SeedEngineerAsync(mcpFactory, "garage-engineer");

        var initial = await GetCaseAsync(client, token, caseId, 90);
        Assert.Equal(["Vehicle mileage", "External estimate"], MissingRequirements(initial));

        // Recording the mileage leaves only the garage's estimate outstanding.
        using (var details = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_update_details", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:garage-mileage",
            reason = "Recorded the vehicle mileage.",
            vehicleRegistration = "AB12CDE",
            vehicleMileage = 44_200,
            vehicleMileageUnit = "miles",
        })))
        {
            _ = await ReadStructuredContentAsync(details);
        }
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));
        Assert.Equal(CaseLifecycleState.NotReady, await StateAsync(mcpFactory, caseId));
        var created = await GetCaseAsync(client, token, caseId, 2);
        Assert.Equal(
            nameof(AuditWorkflowKind.GarageAuthorisationAndInvoice),
            created.GetProperty("auditWorkflow").GetString());
        Assert.Equal([CaseWorkflowConfiguration.ExternalEstimateRequirement], MissingRequirements(created));
        Assert.False(created.GetProperty("holds").GetProperty("originalReportMissing").GetBoolean());

        // Authorise garage is the Engineer's act once the Case is With Engineer.
        using (var early = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:garage-authorise-early",
            action = "authorise_garage",
        })))
        {
            Assert.Contains(
                GarageAuthorisationPolicy.AuthoriseNotOffered,
                await ReadErrorTextAsync(early),
                StringComparison.Ordinal);
        }

        // The upload moves the Case itself, within the one version an upload
        // takes, and the sweep finds nothing left to do.
        var beforeEstimate = await GetWorkflowVersionAsync(mcpFactory, caseId);
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 4, "ExternalEstimate", "garage-estimate.pdf");
        Assert.Equal(CaseLifecycleState.Review, await StateAsync(mcpFactory, caseId));
        Assert.Equal(beforeEstimate + 1, await GetWorkflowVersionAsync(mcpFactory, caseId));
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var completed = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId
                    && row.EventType == GarageAuthorisationPolicy.RequirementsCompletedEventType);
            Assert.Equal(GarageAuthorisationPolicy.ExternalEstimateFiledReason, completed.Reason);
            Assert.Equal(nameof(ActorKind.Automation), completed.ActorKind);
            Assert.Equal(beforeEstimate + 1, completed.AfterVersion);
        }

        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:garage-assign",
            action = "assign_engineer",
            engineerId,
        })))
        {
            Assert.Equal(
                nameof(CaseLifecycleState.ReportPreparation),
                (await ReadStructuredContentAsync(assigned)).GetProperty("state").GetString());
        }

        // Mark done: no reason from the caller, and the Case stays With
        // Engineer with nothing missing and nothing chased.
        Assert.Equal(
            nameof(CaseLifecycleState.ReportPreparation),
            await GarageActionAsync(mcpFactory, client, token, caseId, 6, "authorise_garage", "mcp:garage-authorise"));
        var authorisedRead = await GetCaseAsync(client, token, caseId, 7);
        Assert.Empty(MissingRequirements(authorisedRead));
        Assert.Equal(JsonValueKind.String, authorisedRead.GetProperty("garageAuthorisedAtUtc").ValueKind);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(engineerId, workflow.AssignedEngineerId);
            Assert.NotNull(workflow.GarageAuthorisedAtUtc);
            Assert.Null(workflow.EditLeaseHolder);
            Assert.False(await db.CaseDueWork.AsNoTracking().AnyAsync(row =>
                row.CaseId == caseId && row.MissingMaterialReason == GarageAuthorisationPolicy.AwaitingRepairInvoice));
            var authorised = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId
                    && row.EventType == GarageAuthorisationPolicy.AuthorisedEventType);
            Assert.Equal("Garage authorised.", authorised.Reason);
            Assert.Equal(nameof(ActorKind.Automation), authorised.ActorKind);
        }
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));

        // Undo takes a reason and keeps the Case With Engineer with an
        // Engineer whose account is enabled.
        using (var noReason = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:garage-undo-no-reason",
            action = "undo_garage_authorisation",
        })))
        {
            Assert.Contains("needs a reason", await ReadErrorTextAsync(noReason), StringComparison.Ordinal);
        }
        Assert.Equal(
            nameof(CaseLifecycleState.ReportPreparation),
            await GarageActionAsync(
                mcpFactory, client, token, caseId, 9, "undo_garage_authorisation", "mcp:garage-undo",
                "Marked before the garage answered."));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(engineerId, workflow.AssignedEngineerId);
            Assert.Null(workflow.GarageAuthorisedAtUtc);
        }

        Assert.Equal(
            nameof(CaseLifecycleState.ReportPreparation),
            await GarageActionAsync(
                mcpFactory, client, token, caseId, 10, "authorise_garage", "mcp:garage-authorise-again"));

        // A send that failed holds nothing.
        var generationId = await SeedInitialReportAsync(mcpFactory, caseId);
        var failed = await SeedInitialReportSendAsync(mcpFactory, generationId, Pegasus.Core.Operations.StaffMailState.Failed);
        Assert.False(await PlaceRepairInvoiceHoldAsync(mcpFactory, failed));
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, caseId));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.False(await db.CaseWorkflowEvents.AsNoTracking().AnyAsync(row =>
                row.CaseId == caseId && row.EventType == GarageAuthorisationPolicy.InitialReportSentEventType));
        }

        // The initial report and its automatic hold leave an existing urgency mark.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.CaseWorkflows.Where(row => row.CaseId == caseId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsUrgent, true));
        }
        // The accepted send holds the Case, in the sender's name, once.
        var beforeHold = await GetWorkflowVersionAsync(mcpFactory, caseId);
        var sent = await SeedInitialReportSendAsync(mcpFactory, generationId, Pegasus.Core.Operations.StaffMailState.Sent);
        Assert.True(await PlaceRepairInvoiceHoldAsync(mcpFactory, sent));
        Assert.False(await PlaceRepairInvoiceHoldAsync(mcpFactory, sent));
        // The send's line and the hold take a version each.
        Assert.Equal(beforeHold + 2, await GetWorkflowVersionAsync(mcpFactory, caseId));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(nameof(CaseLifecycleState.Held), workflow.State);
            Assert.True(workflow.IsUrgent);
            Assert.True(workflow.HoldAwaitsRepairInvoice);
            Assert.Equal(GarageAuthorisationPolicy.AwaitingRepairInvoice, workflow.HoldReason);
            var sender = await db.Set<StaffMailSendOperationEntity>().AsNoTracking().SingleAsync(row => row.Id == sent);
            var held = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId && row.EventType == "case_held");
            Assert.Equal(GarageAuthorisationPolicy.AwaitingRepairInvoice, held.Reason);
            Assert.Equal(nameof(ActorKind.Staff), held.ActorKind);
            Assert.Equal(sender.ActorSubjectId, held.ActorSubjectId);
            Assert.Equal($"repair-invoice-hold:{sent:N}", held.OperationKey);
            Assert.Equal(workflow.Version, held.AfterVersion);
            var line = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId
                    && row.EventType == GarageAuthorisationPolicy.InitialReportSentEventType);
            Assert.Equal(GarageAuthorisationPolicy.InitialReportSentReason, line.Reason);
            Assert.Equal(
                line.Reason, Pegasus.Web.Presentation.OperatorLabels.HistoryEvent(line.EventType));
            Assert.Equal(nameof(ActorKind.Staff), line.ActorKind);
            Assert.Equal(sender.ActorSubjectId, line.ActorSubjectId);
            Assert.Equal($"initial-report-sent:{sent:N}", line.OperationKey);
            Assert.Equal(beforeHold + 1, line.AfterVersion);
            Assert.Equal(line.AfterVersion, held.BeforeVersion);
        }
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));

        // The confirmed Repair invoice releases the hold in the act that
        // files it, back to With Engineer with its Engineer.
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 11, "RepairInvoice", "repair-invoice.pdf");
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, caseId));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Equal(engineerId, workflow.AssignedEngineerId);
            Assert.NotNull(workflow.GarageAuthorisedAtUtc);
            Assert.False(workflow.HoldAwaitsRepairInvoice);
            Assert.Null(workflow.HoldReason);
            var returned = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId
                    && row.EventType == GarageAuthorisationPolicy.ReturnedEventType);
            Assert.Equal(GarageAuthorisationPolicy.RepairInvoiceFiledReason, returned.Reason);
            Assert.Equal(nameof(ActorKind.Automation), returned.ActorKind);
            Assert.Equal(workflow.Version, returned.AfterVersion);
        }
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));
        Assert.Empty(MissingRequirements(await GetCaseAsync(client, token, caseId, 12)));

        // The garage is authorised once.
        using var twice = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:garage-authorise-twice",
            action = "authorise_garage",
        }));
        Assert.Contains(
            GarageAuthorisationPolicy.AuthoriseNotOffered,
            await ReadErrorTextAsync(twice),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The sweep releases an automatic hold whose Repair invoice was typed by
    /// a route other than the acts, and never a hold staff placed. A hand
    /// release clears the marker, the send is not held again, and the Case's
    /// next report then waits for the Repair invoice.
    /// </summary>
    [Fact]
    public async Task TheSweepReleasesTheAutomaticHoldAloneAndAHandReleaseLeavesTheInvoiceOwed()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (sweptCaseId, _) = await SeedHeldGarageAuditAsync(mcpFactory, "garage-swept-engineer");
        var (releasedCaseId, releasedSend) = await SeedHeldGarageAuditAsync(mcpFactory, "garage-released-engineer");
        var staffHeldCaseId = await SeedAuthorisedGarageAuditAsync(mcpFactory, "garage-staff-held-engineer");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        Assert.Equal(
            nameof(CaseLifecycleState.Held),
            await GarageActionAsync(
                mcpFactory, client, token, staffHeldCaseId, 1, "hold", "mcp:garage-staff-hold", "Waiting for the garage."));

        // A file typed by another route than these acts waits for the sweep.
        foreach (var (caseId, rpcId) in new[] { (sweptCaseId, 2), (staffHeldCaseId, 3) })
        {
            await AddGarageDocumentAsync(mcpFactory, client, token, caseId, rpcId, "Other", $"garage-letter-{rpcId}.pdf");
            Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, caseId));
            await using var scope = mcpFactory.Services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var letter = await db.Set<DocumentOccurrenceEntity>()
                .SingleAsync(row => row.CaseId == caseId && row.SemanticRole == DocumentSemanticRole.Other);
            letter.SemanticRole = DocumentSemanticRole.RepairInvoice;
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await ReconcileGarageWaitsAsync(mcpFactory));
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, sweptCaseId));
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, staffHeldCaseId));

        // Release Hold by hand clears the marker, and the send already
        // answered is not held again.
        Assert.Equal(
            nameof(CaseLifecycleState.ReportPreparation),
            await GarageActionAsync(
                mcpFactory, client, token, releasedCaseId, 4, "release_hold", "mcp:garage-hand-release",
                "The garage will send the invoice later."));
        Assert.False(await PlaceRepairInvoiceHoldAsync(mcpFactory, releasedSend));
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, releasedCaseId));

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var swept = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == sweptCaseId
                    && row.EventType == GarageAuthorisationPolicy.ReturnedEventType);
            Assert.Equal(GarageAuthorisationPolicy.RepairInvoiceFiledReason, swept.Reason);
            Assert.Equal(nameof(ActorKind.SystemWorker), swept.ActorKind);
            Assert.False((await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == sweptCaseId))
                .HoldAwaitsRepairInvoice);
            Assert.False((await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == staffHeldCaseId))
                .HoldAwaitsRepairInvoice);

            var released = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == releasedCaseId);
            Assert.False(released.HoldAwaitsRepairInvoice);
            Assert.Null(released.HoldReason);
            Assert.Equal(1, await db.CaseWorkflowEvents.AsNoTracking()
                .CountAsync(row => row.CaseId == releasedCaseId && row.EventType == "case_held"));
            // The initial report was sent; without an invoice the next report
            // is still initial after staff release the hold.
            var garage = await CaseGarage.ReadAsync(db, releasedCaseId, CancellationToken.None);
            Assert.False(garage.RepairInvoiceFiled);
            Assert.True(GarageAuthorisationPolicy.MakesInitialReport(garage));
        }
    }

    [Fact]
    public async Task AnotherAcceptedInitialReportSendRecordsAnotherLineAndReholdsAReleasedCase()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (caseId, firstSend) = await SeedHeldGarageAuditAsync(mcpFactory, "resend-engineer");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        Assert.Equal(
            nameof(CaseLifecycleState.ReportPreparation),
            await GarageActionAsync(mcpFactory, client, token, caseId, 1, "release_hold",
                "mcp:release-for-correction", "Correct the initial report."));
        Assert.False(await PlaceRepairInvoiceHoldAsync(mcpFactory, firstSend));

        var correctedGeneration = await SeedInitialReportAsync(mcpFactory, caseId, supersede: true);
        var secondSend = await SeedInitialReportSendAsync(
            mcpFactory, correctedGeneration, Pegasus.Core.Operations.StaffMailState.Sent);
        Assert.True(await PlaceRepairInvoiceHoldAsync(mcpFactory, secondSend));
        Assert.False(await PlaceRepairInvoiceHoldAsync(mcpFactory, secondSend));
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, caseId));
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await db.CaseWorkflowEvents.AsNoTracking().CountAsync(row =>
            row.CaseId == caseId && row.EventType == GarageAuthorisationPolicy.InitialReportSentEventType));
        Assert.Equal(2, await db.CaseWorkflowEvents.AsNoTracking().CountAsync(row =>
            row.CaseId == caseId && row.EventType == "case_held"));
        var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
        Assert.True(workflow.HoldAwaitsRepairInvoice);
    }

    [Fact]
    public async Task RemovingTheInvoiceAfterTheRealReportWasSentKeepsTheInvoiceGate()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (caseId, _) = await SeedHeldGarageAuditAsync(mcpFactory, "invoice-removal-engineer");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 1, "RepairInvoice", "invoice.pdf");
        var realGeneration = await SeedInitialReportAsync(mcpFactory, caseId, initial: false, supersede: true);
        await SeedInitialReportSendAsync(mcpFactory, realGeneration, Pegasus.Core.Operations.StaffMailState.Sent);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var invoice = await db.Set<DocumentOccurrenceEntity>()
            .SingleAsync(item => item.CaseId == caseId && item.SemanticRole == DocumentSemanticRole.RepairInvoice);
        invoice.SemanticRole = DocumentSemanticRole.Other;
        await db.SaveChangesAsync();

        var garage = await CaseGarage.ReadAsync(db, caseId, CancellationToken.None);
        Assert.False(garage.RepairInvoiceFiled);
        Assert.True(garage.InitialAndRealReportSent);
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(garage));
    }

    /// <summary>
    /// A real report whose send staff recorded with Mark report sent counts
    /// as sent for the invoice gate while the mark is current; removing the
    /// mark takes it out again.
    /// </summary>
    [Fact]
    public async Task RemovingTheInvoiceAfterTheRealReportWasMarkedSentKeepsTheInvoiceGate()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (caseId, _) = await SeedHeldGarageAuditAsync(mcpFactory, "invoice-mark-engineer");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 1, "RepairInvoice", "invoice.pdf");
        var realGeneration = await SeedInitialReportAsync(mcpFactory, caseId, initial: false, supersede: true);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var mark = new CaseDeclaredReportSendEntity
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            Channel = nameof(ReportSendChannel.WhatsApp),
            MarkedAtUtc = DateTimeOffset.UtcNow,
            MarkedByKind = nameof(ActorKind.Staff),
            MarkedBySubjectId = Guid.NewGuid().ToString("D"),
            CreditedEngineerId = Guid.NewGuid(),
            GenerationId = realGeneration
        };
        db.CaseDeclaredReportSends.Add(mark);
        var invoice = await db.Set<DocumentOccurrenceEntity>()
            .SingleAsync(item => item.CaseId == caseId && item.SemanticRole == DocumentSemanticRole.RepairInvoice);
        invoice.SemanticRole = DocumentSemanticRole.Other;
        await db.SaveChangesAsync();

        var garage = await CaseGarage.ReadAsync(db, caseId, CancellationToken.None);
        Assert.False(garage.RepairInvoiceFiled);
        Assert.True(garage.InitialAndRealReportSent);
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(garage));

        mark.UndoneAtUtc = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        Assert.False((await CaseGarage.ReadAsync(db, caseId, CancellationToken.None)).InitialAndRealReportSent);
    }

    /// <summary>
    /// Readiness is not applied to a held Case, so Release Hold applies what
    /// was filed while it was held: a garage Audit whose External estimate
    /// arrived on hold enters Review on release, not Not ready with nothing
    /// missing.
    /// </summary>
    [Fact]
    public async Task ReleaseHoldMovesACaseWhoseRequirementsWereMetWhileItWasHeld()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(
            mcpFactory,
            caseType: CaseType.Audit,
            principalAuditWorkflowCode: PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await RecordGarageVehicleAsync(mcpFactory, client, token, caseId, 1);
        Assert.Equal(CaseLifecycleState.NotReady, await StateAsync(mcpFactory, caseId));

        Assert.Equal(
            nameof(CaseLifecycleState.Held),
            await GarageActionAsync(
                mcpFactory, client, token, caseId, 2, "hold", "mcp:garage-hold", "Waiting for the garage."));
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 3, "ExternalEstimate", "held-estimate.pdf");
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, caseId));
        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));

        Assert.Equal(
            nameof(CaseLifecycleState.Review),
            await GarageActionAsync(
                mcpFactory, client, token, caseId, 4, "release_hold", "mcp:garage-release", "The garage replied."));
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.Equal(
            nameof(Pegasus.Core.Tasks.CaseDueWorkState.Stopped),
            (await db.CaseDueWork.AsNoTracking().SingleAsync(row => row.CaseId == caseId)).State);
        // The release is its own line, and the move a line of its own after
        // it, in the words the sweep uses.
        var released = await db.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId && row.EventType == "case_hold_released");
        var completed = await db.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(row => row.CaseId == caseId
                && row.EventType == GarageAuthorisationPolicy.RequirementsCompletedEventType);
        Assert.Equal("The garage replied.", released.Reason);
        Assert.Equal(GarageAuthorisationPolicy.ExternalEstimateFiledReason, completed.Reason);
        Assert.Equal(released.AfterVersion, completed.BeforeVersion);
        Assert.Equal(nameof(ActorKind.Automation), completed.ActorKind);
    }

    /// <summary>
    /// A Case that is not a Garage authorisation and invoice Audit has no
    /// garage to authorise, and files of those types do not move it.
    /// </summary>
    [Fact]
    public async Task AuthoriseGarageIsRefusedOnACaseWithoutTheMilestone()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await EnsureInReviewAsync(mcpFactory, client, token, caseId);
        var engineerId = await SeedEngineerAsync(mcpFactory, "inspection-engineer");
        using (var assigned = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:no-garage-assign",
            action = "assign_engineer",
            engineerId,
        })))
        {
            _ = await ReadStructuredContentAsync(assigned);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:no-garage-authorise",
            action = "authorise_garage",
        })))
        {
            Assert.Contains(
                GarageAuthorisationPolicy.AuthoriseNotOffered,
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
            operationKey = "mcp:no-garage-undo",
            action = "undo_garage_authorisation",
            reason = "There is nothing to undo.",
        })))
        {
            Assert.Contains(
                GarageAuthorisationPolicy.UndoNotOffered,
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, caseId));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.Null((await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId))
                .GarageAuthorisedAtUtc);
            Assert.False(await db.CaseWorkflowEvents.AsNoTracking().AnyAsync(row =>
                row.CaseId == caseId
                && (row.EventType == GarageAuthorisationPolicy.AuthorisedEventType
                    || row.EventType == GarageAuthorisationPolicy.UndoneEventType)));
        }
        var read = await GetCaseAsync(client, token, caseId, 4);
        Assert.Equal(
            nameof(AuditWorkflowKind.OriginalEngineerReport),
            read.GetProperty("auditWorkflow").GetString());
    }

    /// <summary>
    /// The Case page's half of the milestone: the Next action is
    /// Authorise garage with one Mark done button that posts with no reason,
    /// the authorised Case's page no longer draws Mark done, and the
    /// Actions menu's Undo garage authorisation posts its reason.
    /// </summary>
    [Fact]
    public async Task TheCasePageMarksTheGarageAuthorisedInOnePostAndUndoesItWithAReason()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var caseId = await SeedAcceptedCaseAsync(
            factory,
            caseType: CaseType.Audit,
            principalAuditWorkflowCode: PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        var engineerId = await SeedEngineerAsync(factory, "garage-page-engineer");
        // The fixture puts the Case With Engineer with its Engineer; the way
        // there is the test above's.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId} WHERE CaseId = {caseId}");
        }
        using var staff = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost")
        });

        var withEngineer = await CaseWebTestSupport.GetHtmlAsync(staff, $"/Cases/{caseId:D}");
        var markDone = System.Text.RegularExpressions.Regex.Match(
            withEngineer,
            "<form[^>]*data-authorise-garage[^>]*>.*?</form>",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(markDone.Success, "The Next action must draw Authorise garage's Mark done form.");
        Assert.Contains(
            $"/Cases/{caseId:D}/Workflow?handler=AuthoriseGarage",
            System.Net.WebUtility.HtmlDecode(markDone.Value),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">Mark done</button>", markDone.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"reason\"", markDone.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<strong data-next-label>Authorise garage</strong>", withEngineer, StringComparison.Ordinal);
        Assert.DoesNotContain("case-undo-garage-authorisation-dialog", withEngineer, StringComparison.Ordinal);

        using (var posted = await staff.PostAsync(
            $"/Cases/{caseId:D}/Workflow?handler=AuthoriseGarage",
            CaseWebTestSupport.Form(
                CaseWebTestSupport.AntiforgeryValue(withEngineer),
                ("id", caseId.ToString("D")),
                ("expectedVersion", CaseWebTestSupport.InputValue(markDone.Value, "expectedVersion")),
                ("operationKey", CaseWebTestSupport.InputValue(markDone.Value, "operationKey")))))
        {
            Assert.Equal(System.Net.HttpStatusCode.Redirect, posted.StatusCode);
        }
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(factory, caseId));

        var waiting = await CaseWebTestSupport.GetHtmlAsync(staff, $"/Cases/{caseId:D}");
        Assert.DoesNotContain("data-authorise-garage", waiting, StringComparison.Ordinal);
        Assert.Contains(
            "data-dialog-open=\"case-undo-garage-authorisation-dialog\"", waiting, StringComparison.Ordinal);
        var undo = System.Text.RegularExpressions.Regex.Match(
            waiting,
            "<div id=\"case-undo-garage-authorisation-dialog\".*?</form>",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        Assert.True(undo.Success, "The Case page must draw the Undo garage authorisation dialog.");
        Assert.Contains(
            $"/Cases/{caseId:D}/Workflow?handler=UndoGarageAuthorisation",
            System.Net.WebUtility.HtmlDecode(undo.Value),
            StringComparison.OrdinalIgnoreCase);

        using (var posted = await staff.PostAsync(
            $"/Cases/{caseId:D}/Workflow?handler=UndoGarageAuthorisation",
            CaseWebTestSupport.Form(
                CaseWebTestSupport.AntiforgeryValue(waiting),
                ("id", caseId.ToString("D")),
                ("expectedVersion", CaseWebTestSupport.InputValue(undo.Value, "expectedVersion")),
                ("operationKey", CaseWebTestSupport.InputValue(undo.Value, "operationKey")),
                ("Reason", "Marked on the wrong Case."))))
        {
            Assert.Equal(System.Net.HttpStatusCode.Redirect, posted.StatusCode);
        }
        Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(factory, caseId));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var workflow = await db.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId);
            Assert.Null(workflow.GarageAuthorisedAtUtc);
            Assert.Equal(engineerId, workflow.AssignedEngineerId);
            var undone = await db.CaseWorkflowEvents.AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId
                    && row.EventType == GarageAuthorisationPolicy.UndoneEventType);
            Assert.Equal("Marked on the wrong Case.", undone.Reason);
            Assert.Equal(nameof(ActorKind.Staff), undone.ActorKind);
        }
    }

    /// <summary>
    /// Undo garage authorisation stales a current initial report, made
    /// because the garage was authorised, and leaves any other report alone.
    /// </summary>
    [Fact]
    public async Task UndoGarageAuthorisationStalesAnInitialReportAlone()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var initialCaseId = await SeedAuthorisedGarageAuditAsync(mcpFactory, "garage-undo-initial-engineer");
        var otherCaseId = await SeedAuthorisedGarageAuditAsync(mcpFactory, "garage-undo-other-engineer");
        var initialId = await SeedInitialReportAsync(mcpFactory, initialCaseId);
        var otherId = await SeedInitialReportAsync(mcpFactory, otherCaseId, initial: false);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        foreach (var (caseId, rpcId) in new[] { (initialCaseId, 1), (otherCaseId, 2) })
        {
            await GarageActionAsync(
                mcpFactory, client, token, caseId, rpcId, "undo_garage_authorisation", $"mcp:garage-undo-stale-{rpcId}",
                "Marked before the garage answered.");
        }

        Assert.Equal(nameof(Pegasus.Core.Reports.CaseReportGenerationState.Stale), await GenerationStateAsync(mcpFactory, initialId));
        Assert.Equal(nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed), await GenerationStateAsync(mcpFactory, otherId));
    }

    /// <summary>
    /// Change type to Repair invoice on a garage Audit on its automatic hold
    /// releases the hold in that act and stales the report; a change away
    /// from Repair invoice stales it too.
    /// </summary>
    [Fact]
    public async Task ChangingATypeToOrFromRepairInvoiceStalesTheReportAndEndsTheHold()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var (caseId, _) = await SeedHeldGarageAuditAsync(mcpFactory, "garage-retype-engineer");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 1, "Other", "garage-retype.pdf");
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(mcpFactory, caseId));
        Guid occurrenceId;
        Guid generationId;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            occurrenceId = (await db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId && row.SemanticRole == DocumentSemanticRole.Other)).Id;
            generationId = (await db.Set<CaseReportGenerationEntity>().AsNoTracking()
                .SingleAsync(row => row.CaseId == caseId)).Id;
        }

        foreach (var (semanticRole, rpcId) in new[] { ("RepairInvoice", 2), ("Other", 3) })
        {
            // The upload staled the report; only the change of type is read here.
            await using (var scope = mcpFactory.Services.CreateAsyncScope())
            {
                await using var db = await scope.ServiceProvider
                    .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
                await db.Set<CaseReportGenerationEntity>()
                    .Where(row => row.Id == generationId)
                    .ExecuteUpdateAsync(set => set.SetProperty(
                        row => row.State, nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed)));
            }
            using var set = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_document_action", new
            {
                caseId,
                expectedVersion = await GetWorkflowVersionAsync(mcpFactory, caseId),
                operationKey = $"mcp:garage-retype-{rpcId}",
                action = "set_type",
                occurrenceId,
                versionId = await VersionIdAsync(mcpFactory, occurrenceId),
                semanticRole,
                reason = "The file was typed wrongly.",
            }));
            _ = await ReadStructuredContentAsync(set);

            Assert.Equal(nameof(Pegasus.Core.Reports.CaseReportGenerationState.Stale), await GenerationStateAsync(mcpFactory, generationId));
            Assert.Equal(CaseLifecycleState.ReportPreparation, await StateAsync(mcpFactory, caseId));
        }

        await using var readScope = mcpFactory.Services.CreateAsyncScope();
        await using var read = await readScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        Assert.False((await read.CaseWorkflows.AsNoTracking().SingleAsync(row => row.CaseId == caseId))
            .HoldAwaitsRepairInvoice);
        Assert.Equal(1, await read.CaseWorkflowEvents.AsNoTracking()
            .CountAsync(row => row.CaseId == caseId && row.EventType == GarageAuthorisationPolicy.ReturnedEventType));
    }

    private static async Task<string> GenerationStateAsync(WebApplicationFactory<Program> factory, Guid generationId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return (await db.Set<CaseReportGenerationEntity>().AsNoTracking()
            .SingleAsync(row => row.Id == generationId)).State;
    }

    /// <summary>
    /// A garage Audit whose estimate is filed and which images alone hold
    /// moves into Review once images are no longer required. The garage
    /// reconciliation leaves it: nothing was filed.
    /// </summary>
    [Fact]
    public async Task ARelaxedRequirementMovesOnAGarageAuditItAloneHeld()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(
            mcpFactory,
            caseType: CaseType.Audit,
            principalAuditWorkflowCode: PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        await RecordGarageVehicleAsync(mcpFactory, client, token, caseId, 1);

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            (await db.Cases.SingleAsync(row => row.Id == caseId)).ImagesComplete = false;
            var configuration = await db.Set<WorkflowConfigurationEntity>().SingleAsync();
            configuration.RequireImages = false;
            configuration.Version++;
            await db.SaveChangesAsync();
        }

        // Nothing moves before the garage's estimate is filed. It is filed
        // here as another type, then typed, so the filing itself moves nothing.
        Assert.Equal(0, await ReconcileRelaxedRequirementsAsync(mcpFactory));
        await AddGarageDocumentAsync(mcpFactory, client, token, caseId, 2, "Other", "garage-relaxed.pdf");
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var letter = await db.Set<DocumentOccurrenceEntity>()
                .SingleAsync(row => row.CaseId == caseId && row.SemanticRole == DocumentSemanticRole.Other);
            letter.SemanticRole = DocumentSemanticRole.ExternalEstimate;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await ReconcileGarageWaitsAsync(mcpFactory));
        Assert.Equal(CaseLifecycleState.NotReady, await StateAsync(mcpFactory, caseId));
        Assert.Equal(1, await ReconcileRelaxedRequirementsAsync(mcpFactory));
        Assert.Equal(CaseLifecycleState.Review, await StateAsync(mcpFactory, caseId));
    }

    private static async Task<int> ReconcileRelaxedRequirementsAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReconcileRelaxedRequirements>()
            .ExecuteAsync(25, CancellationToken.None);
    }

    /// <summary>
    /// A Garage authorisation and invoice Audit With Engineer, with its
    /// Engineer, its garage authorised: the state Mark done leaves it in.
    /// </summary>
    private static async Task<Guid> SeedAuthorisedGarageAuditAsync(WebApplicationFactory<Program> factory, string engineer)
    {
        var caseId = await SeedAcceptedCaseAsync(
            factory,
            caseType: CaseType.Audit,
            principalAuditWorkflowCode: PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        var engineerId = await SeedEngineerAsync(factory, engineer);
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {engineerId}, GarageAuthorisedAtUtc = {DateTimeOffset.UtcNow} WHERE CaseId = {caseId}");
        return caseId;
    }

    /// <summary>
    /// An authorised garage Audit whose initial report was sent: held
    /// awaiting the repair invoice by the hold the send asks for.
    /// </summary>
    private static async Task<(Guid CaseId, Guid SendId)> SeedHeldGarageAuditAsync(
        WebApplicationFactory<Program> factory, string engineer)
    {
        var caseId = await SeedAuthorisedGarageAuditAsync(factory, engineer);
        var generationId = await SeedInitialReportAsync(factory, caseId);
        var sendId = await SeedInitialReportSendAsync(factory, generationId, Pegasus.Core.Operations.StaffMailState.Sent);
        Assert.True(await PlaceRepairInvoiceHoldAsync(factory, sendId));
        Assert.Equal(CaseLifecycleState.Held, await StateAsync(factory, caseId));
        return (caseId, sendId);
    }

    /// <summary>A confirmed report of the Case's work, initial unless said otherwise.</summary>
    private static async Task<Guid> SeedInitialReportAsync(
        WebApplicationFactory<Program> factory, Guid caseId, bool initial = true, bool supersede = false, Guid? workId = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var id = Guid.NewGuid();
        db.Add(new CaseReportGenerationEntity
        {
            Id = id,
            CaseId = caseId,
            WorkId = workId ?? caseId,
            CaseVersion = 1,
            SnapshotHash = id.ToString("N").PadRight(64, '0'),
            SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, $"seed-initial-{id:N}"),
            TemplateVersion = "assessment-report/v1",
            RendererVersion = "renderer/v1",
            State = nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed),
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            IsInitial = initial,
            Version = 1
        });
        await db.SaveChangesAsync();
        if (supersede)
        {
            await db.Set<CaseReportGenerationEntity>()
                .Where(item => item.WorkId == (workId ?? caseId) && item.Id != id && item.SupersededById == null)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, nameof(Pegasus.Core.Reports.CaseReportGenerationState.Stale))
                    .SetProperty(item => item.SupersededById, id));
        }
        return id;
    }

    /// <summary>
    /// A repeated generate_report whose generation went stale is refused while a document of its
    /// press was never made, with no Case lease, and is answered from its record once all were.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedReportGenerationThatWentStaleIsAnsweredOnlyIfItWasFinished(bool feeNoteMade)
    {
        const string operationKey = "mcp:generate-stale";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(host, caseId);
        var generationId = await SeedConfirmedAssessmentReportAsync(host, caseId);
        var fingerprint = AutomationReplayHash.For("pegasus_report_action", ActionActor.Automation(ClientId), new
        {
            expectedVersion = version, action = "generate_report", work = (string?)null, generationId = (Guid?)null,
            artifactId = (Guid?)null, evidenceId = (Guid?)null, channel = (string?)null, fromMailboxId = (Guid?)null,
            declarationId = (Guid?)null, reason = (string?)null
        });
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var generation = await db.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
            generation.State = nameof(CaseReportGenerationState.Stale);
            var report = await db.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.GenerationId == generationId);
            report.OperationKey = operationKey;
            db.ActionHistory.Add(DocumentActionHistory.Succeeded(
                "case", caseId.ToString("D"), EfCaseReportGenerationStore.FrozenEventKind,
                ActionActor.Automation(ClientId), DateTimeOffset.UtcNow, operationKey, "Generate the immutable case report",
                afterJson: CaseOperationReplay.WithCallerRequestHash(
                    DocumentActionHistory.Serialize(new { GenerationId = generationId }), fingerprint)));
            if (feeNoteMade)
            {
                var documentId = Guid.NewGuid();
                var versionId = Guid.NewGuid();
                var sha256 = new string('b', 64);
                db.AddRange(
                    new CaseDocumentEntity
                    {
                        Id = documentId,
                        CaseId = caseId,
                        Ordinal = 2,
                        SourceOccurrenceIdentity = $"mcp-stale-fee-note:{generationId:N}"
                    },
                    new DocumentVersionEntity
                    {
                        Id = versionId,
                        DocumentId = documentId,
                        Version = 1,
                        FileName = "fee-note.pdf",
                        MediaType = "application/pdf",
                        ContentLength = 10,
                        Sha256 = sha256,
                        BoxFileId = $"file-{versionId:N}",
                        BoxVersionId = $"version-{versionId:N}",
                        CustodyStatus = DocumentCustodyStatus.Confirmed,
                        CreatedAtUtc = DateTimeOffset.UtcNow,
                        CreatedBy = ClientId,
                        IsCurrent = true
                    },
                    new GeneratedCaseArtifactEntity
                    {
                        Id = Guid.NewGuid(),
                        GenerationId = generationId,
                        VersionId = versionId,
                        Kind = nameof(CaseReportArtifactKind.FeeNote),
                        Sha256 = sha256,
                        State = nameof(CaseReportArtifactStatus.Confirmed),
                        OperationKey = $"mcp-stale-fee-note:{generationId:N}"
                    });
            }
            await db.SaveChangesAsync();
        }

        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_report_action", new
        {
            caseId, expectedVersion = version, operationKey, action = "generate_report"
        }));
        if (feeNoteMade)
        {
            var answer = await ReadStructuredContentAsync(repeat);
            Assert.True(answer.GetProperty("isReplay").GetBoolean());
            Assert.Equal(generationId, answer.GetProperty("generationId").GetGuid());
        }
        else
        {
            Assert.Contains("The report generation is stale", await ReadErrorTextAsync(repeat), StringComparison.Ordinal);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseEditLeaseOperations WHERE CaseId = '{caseId:D}'"));
    }

    /// <summary>
    /// A repeated generate_repair_spec or generate_image_pack whose document failed on a generation
    /// that has gone stale since is refused with no Case lease: no repeat can make it from there.
    /// </summary>
    [Theory]
    [InlineData("generate_repair_spec", nameof(CaseReportArtifactKind.RepairSpecification))]
    [InlineData("generate_image_pack", nameof(CaseReportArtifactKind.ImagePack))]
    public async Task ARepeatedCompanionThatFailedOnAStaleGenerationIsRefused(string action, string kind)
    {
        const string operationKey = "mcp:companion-stale";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var version = await GetWorkflowVersionAsync(host, caseId);
        var generationId = await SeedConfirmedAssessmentReportAsync(host, caseId);
        var fingerprint = AutomationReplayHash.For("pegasus_report_action", ActionActor.Automation(ClientId), new
        {
            expectedVersion = version, action, work = (string?)null, generationId = (Guid?)generationId,
            artifactId = (Guid?)null, evidenceId = (Guid?)null, channel = (string?)null, fromMailboxId = (Guid?)null,
            declarationId = (Guid?)null, reason = (string?)null
        });
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var generation = await db.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
            generation.State = nameof(CaseReportGenerationState.Stale);
            db.Add(new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(),
                GenerationId = generationId,
                Kind = kind,
                State = nameof(CaseReportArtifactStatus.Failed),
                FailureCode = "test_custody_failure",
                OperationKey = operationKey
            });
            db.ActionHistory.Add(DocumentActionHistory.Succeeded(
                "case", caseId.ToString("D"), EfCaseReportGenerationStore.FrozenEventKind,
                ActionActor.Automation(ClientId), DateTimeOffset.UtcNow, operationKey, "Generate the companion document",
                afterJson: CaseOperationReplay.WithCallerRequestHash(
                    DocumentActionHistory.Serialize(new { GenerationId = generationId }), fingerprint)));
            await db.SaveChangesAsync();
        }

        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_report_action", new
        {
            caseId, expectedVersion = version, operationKey, action, generationId
        }));

        Assert.Contains("The report generation is stale", await ReadErrorTextAsync(repeat), StringComparison.Ordinal);
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseEditLeaseOperations WHERE CaseId = '{caseId:D}'"));
    }

    internal static async Task<Guid> SeedConfirmedAssessmentReportAsync(
        WebApplicationFactory<Program> factory,
        Guid caseId,
        int documentOrdinal = 1,
        Guid? workId = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        var sha256 = new string('a', 64);
        var snapshotIdentity = $"mcp-mark-report:{generationId:N}";
        db.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = documentOrdinal,
                SourceOccurrenceIdentity = $"mcp-mark-report:{generationId:N}"
            },
            new DocumentVersionEntity
            {
                Id = versionId,
                DocumentId = documentId,
                Version = 1,
                FileName = "assessment-report.pdf",
                MediaType = "application/pdf",
                ContentLength = 10,
                Sha256 = sha256,
                BoxFileId = $"file-{versionId:N}",
                BoxVersionId = $"version-{versionId:N}",
                CustodyStatus = DocumentCustodyStatus.Confirmed,
                CreatedAtUtc = now,
                CreatedBy = ClientId,
                IsCurrent = true
            },
            new CaseReportGenerationEntity
            {
                Id = generationId,
                CaseId = caseId,
                WorkId = workId ?? caseId,
                CaseVersion = 1,
                SnapshotHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotIdentity))),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, snapshotIdentity),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(Pegasus.Core.Reports.CaseReportGenerationState.Confirmed),
                GeneratedAtUtc = now,
                Version = 1
            },
            new GeneratedCaseArtifactEntity
            {
                Id = Guid.NewGuid(),
                GenerationId = generationId,
                VersionId = versionId,
                Kind = nameof(CaseReportArtifactKind.AssessmentReport),
                Sha256 = sha256,
                State = nameof(CaseReportArtifactStatus.Confirmed),
                OperationKey = $"mcp-mark-report-artifact:{generationId:N}"
            });
        await db.SaveChangesAsync();
        return generationId;
    }

    private static async Task SupersedeReportGenerationAsync(
        WebApplicationFactory<Program> factory,
        Guid generationId,
        Guid successorId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var previous = await db.Set<CaseReportGenerationEntity>().SingleAsync(item => item.Id == generationId);
        previous.SupersededById = successorId;
        await db.SaveChangesAsync();
    }

    /// <summary>A staff send of the generation, in <paramref name="state"/>.</summary>
    private static async Task<Guid> SeedInitialReportSendAsync(
        WebApplicationFactory<Program> factory, Guid generationId, Pegasus.Core.Operations.StaffMailState state)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        db.Set<StaffMailSendOperationEntity>().Add(new()
        {
            Id = id,
            ActorKind = ActorKind.Staff,
            ActorSubjectId = Guid.NewGuid().ToString("D"),
            MailboxId = Guid.NewGuid(),
            MailboxGeneration = 1,
            OperationKey = $"send:{id:N}",
            PayloadHash = new string('2', 64),
            Purpose = Pegasus.Core.Operations.StaffMailPurpose.CaseReport,
            ContextId = generationId,
            ContextVersion = 1,
            ComposeMode = Pegasus.Core.Operations.StaffMailComposeMode.New,
            RecipientsJson = "[]",
            Subject = "initial report",
            Body = "initial report",
            AttachmentsJson = "[]",
            State = state,
            CorrelationMarker = "test",
            CreatedAtUtc = now,
            RequestedAtUtc = now,
            Version = 1,
            ConcurrencyToken = Guid.NewGuid()
        });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The hold a send asks for, as the send and the Sent Items poll ask it.</summary>
    private static async Task<bool> PlaceRepairInvoiceHoldAsync(WebApplicationFactory<Program> factory, Guid sendId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PlaceRepairInvoiceHold>()
            .ExecuteAsync(sendId, CancellationToken.None);
    }

    /// <summary>Records the registration and the mileage, so only the garage's estimate keeps the Case Not ready.</summary>
    private static async Task RecordGarageVehicleAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        string token,
        Guid caseId,
        int rpcId)
    {
        using var details = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_case_update_details", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(factory, caseId),
            operationKey = $"mcp:garage-vehicle-{rpcId}",
            reason = "Recorded the vehicle mileage.",
            vehicleRegistration = "AB12CDE",
            vehicleMileage = 44_200,
            vehicleMileageUnit = "miles",
        }));
        _ = await ReadStructuredContentAsync(details);
    }

    private static async Task<int> ReconcileGarageWaitsAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReconcileGarageWaits>()
            .ExecuteAsync(25, CancellationToken.None);
    }

    private static async Task<JsonElement> GetCaseAsync(HttpClient client, string token, Guid caseId, int rpcId)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId,
            "pegasus_case_get", new { caseId, limit = 1 }));
        return await ReadStructuredContentAsync(response);
    }

    private static string[] MissingRequirements(JsonElement read) =>
        read.GetProperty("holds").GetProperty("missingRequirements")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();

    /// <summary>One garage act under its own one-command lease; returns the Case's state after it.</summary>
    private static async Task<string?> GarageActionAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        string token,
        Guid caseId,
        int rpcId,
        string action,
        string operationKey,
        string? reason = null)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_case_action", new
        {
            caseId,
            expectedVersion = await GetWorkflowVersionAsync(factory, caseId),
            operationKey,
            action,
            reason,
        }));
        var result = await ReadStructuredContentAsync(response);
        Assert.Equal(action, result.GetProperty("action").GetString());
        return result.GetProperty("state").GetString();
    }

    /// <summary>Files one document of <paramref name="semanticRole"/> under a one-command lease.</summary>
    private static async Task AddGarageDocumentAsync(
        WebApplicationFactory<Program> factory,
        HttpClient client,
        string token,
        Guid caseId,
        int rpcId,
        string semanticRole,
        string fileName)
    {
        using var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_document_add", new
        {
            caseId,
            fileName,
            mediaType = "application/pdf",
            contentBase64 = Convert.ToBase64String(Encoding.ASCII.GetBytes($"%PDF-1.4 {fileName}")),
            semanticRole,
            expectedCaseVersion = await GetWorkflowVersionAsync(factory, caseId),
            operationKey = $"mcp:garage-file-{rpcId}",
        }));
        _ = await ReadStructuredContentAsync(response);
    }

    private static async Task<CaseLifecycleState> StateAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
            .GetAsync(caseId, CancellationToken.None)
            ?? throw new InvalidOperationException("The seeded case has no workflow.");
        return workflow.State;
    }

    internal static async Task<Guid> SeedEngineerAsync(WebApplicationFactory<Program> factory, string userName)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var engineerId = Guid.NewGuid();
        var role = await db.Roles.SingleOrDefaultAsync(row => row.NormalizedName == "ENGINEER");
        if (role is null)
        {
            role = new IdentityRole<Guid> { Id = Guid.NewGuid(), Name = "Engineer", NormalizedName = "ENGINEER" };
            db.Roles.Add(role);
        }
        var unique = $"{userName}-{engineerId:N}";
        db.Users.Add(new PegasusIdentityUser
        {
            Id = engineerId,
            UserName = unique,
            NormalizedUserName = unique.ToUpperInvariant(),
            IsEnabled = true,
            MustChangePassword = false,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            ConcurrencyStamp = Guid.NewGuid().ToString("N"),
        });
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = engineerId, RoleId = role.Id });
        await db.SaveChangesAsync();
        return engineerId;
    }

    private static async Task<Guid> VersionIdAsync(WebApplicationFactory<Program> factory, Guid occurrenceId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return await db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .Where(row => row.Id == occurrenceId)
            .Select(row => row.VersionId)
            .SingleAsync();
    }

    private static async Task<Guid> SeedImageAsync(WebApplicationFactory<Program> factory, Guid caseId)
    {
        var bytes = Encoding.UTF8.GetBytes("automation image tag fixture");
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        db.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId, CaseId = caseId, Ordinal = 1, SourceOccurrenceIdentity = "automation:image-tag-fixture",
            },
            new DocumentVersionEntity
            {
                Id = versionId, DocumentId = documentId, Version = 1, FileName = "front.jpg", MediaType = "image/jpeg",
                ContentLength = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                CustodyStatus = DocumentCustodyStatus.Confirmed, CreatedAtUtc = DateTimeOffset.UtcNow,
                CreatedBy = ClientId, IsCurrent = true,
            },
            new DocumentOccurrenceEntity
            {
                Id = occurrenceId, CaseId = caseId, DocumentId = documentId, VersionId = versionId, Ordinal = 1,
                SourceOccurrenceIdentity = "automation:image-tag-fixture", OperationKey = "mcp-image-fixture",
                SemanticRole = DocumentSemanticRole.Image, Source = DocumentSource.Automation,
                RecordedAtUtc = DateTimeOffset.UtcNow,
            });
        await db.SaveChangesAsync();
        return occurrenceId;
    }
}
