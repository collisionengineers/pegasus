using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The same connector call made twice, over real HTTP and LocalDB: the repeat
/// is answered from the record its owner keeps, with no Case lease and nothing
/// asked of a provider or a renderer, and the key with anything changed is refused.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationCallReplayIngressTests
{
    private const string ReplacementCode = "REPLAY";
    private const string NoLease = "Refused: no active edit authority is held for this case.";
    private const string DifferentInputs = "with different inputs";

    [Theory]
    [InlineData("create_linked_replacement", "replacementCaseId")]
    [InlineData("vehicle_lookup", "vehicleLookupWorkItemId")]
    [InlineData("vehicle_history_check", "vehicleHistoryCheck")]
    [InlineData("manual_chase", null)]
    public async Task ARepeatedCaseActIsAnsweredFromItsRecordWithNoLease(string action, string? answer)
    {
        var history = new CountingHistory(VehicleHistoryCheckResult.Found([]));
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithVehicleProviders(factory, history);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await SeedChasedCaseAsync(host);
        await ImageIntakeTestData.SeedPrincipalAsync(host.Services, ReplacementCode);
        var arguments = await ArgumentsAsync(host, caseId, action);

        JsonElement first;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_action", arguments)))
        {
            first = await ReadStructuredContentAsync(response);
        }
        Assert.False(first.GetProperty("isReplay").GetBoolean());
        var claims = await LeaseClaimsAsync(host, caseId);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_action", arguments)))
        {
            var repeat = await ReadStructuredContentAsync(response);
            Assert.True(repeat.GetProperty("isReplay").GetBoolean());
            Assert.Equal(first.GetProperty("caseVersion").GetInt64(), repeat.GetProperty("caseVersion").GetInt64());
            Assert.Equal(first.GetProperty("state").GetString(), repeat.GetProperty("state").GetString());
            if (answer is not null)
            {
                Assert.False(string.IsNullOrEmpty(first.GetProperty(answer).GetString()));
                Assert.Equal(first.GetProperty(answer).GetString(), repeat.GetProperty(answer).GetString());
            }
        }

        var changed = new Dictionary<string, object?>(arguments) { ["expectedVersion"] = 97L };
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_case_action", changed)))
        {
            Assert.Contains(DifferentInputs, await ReadErrorTextAsync(response), StringComparison.Ordinal);
        }

        Assert.Equal(claims, await LeaseClaimsAsync(host, caseId));
        Assert.Equal(action == "vehicle_history_check" ? 1 : 0, history.Calls);
    }

    /// <summary>A record that holds no fingerprint is checked under the lease, as every repeat of it was.</summary>
    [Fact]
    public async Task ARecordWithNoFingerprintStillNeedsTheLease()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithVehicleProviders(factory, new CountingHistory(VehicleHistoryCheckResult.NotFound));
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await SeedChasedCaseAsync(host);
        var arguments = await ArgumentsAsync(host, caseId, "vehicle_lookup");
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_action", arguments)))
        {
            Assert.False((await ReadStructuredContentAsync(response)).GetProperty("isReplay").GetBoolean());
        }
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await ContextAsync(scope))
        {
            Assert.Equal(1, await db.CaseWorkflowEvents
                .Where(item => item.CaseId == caseId && item.EventType == "vehicle_lookup_requested"
                    && item.ResultJson != null)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.ResultJson, (string?)null)));
        }

        using var repeat = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_action", arguments));

        Assert.Contains(NoLease, await ReadErrorTextAsync(repeat), StringComparison.Ordinal);
    }

    /// <summary>A check Experian held no vehicle for wrote nothing, so its repeat is a new check.</summary>
    [Fact]
    public async Task AHistoryCheckThatFoundNoVehicleAsksAgain()
    {
        var history = new CountingHistory(VehicleHistoryCheckResult.NotFound);
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithVehicleProviders(factory, history);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await SeedChasedCaseAsync(host);
        var version = await GetWorkflowVersionAsync(host, caseId);
        var lease = await BeginEditAsync(client, token, caseId, version, rpcId: 10);
        var arguments = await ArgumentsAsync(host, caseId, "vehicle_history_check");
        arguments["expectedVersion"] = lease.CaseVersion;
        arguments["editLeaseToken"] = lease.LeaseToken;

        for (var call = 1; call <= 2; call++)
        {
            using var response = await PostMcpAsync(
                client, token, ToolCallPayload(call, "pegasus_case_action", arguments));
            var answered = await ReadStructuredContentAsync(response);
            Assert.Equal("not_found", answered.GetProperty("vehicleHistoryCheck").GetString());
            Assert.False(answered.GetProperty("isReplay").GetBoolean());
            Assert.Equal(call, history.Calls);
        }
    }

    [Fact]
    public async Task ARepeatedReportActIsAnsweredFromItsRecordAndRendersNothing()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var automation = WithAutomationMcp(factory);
        using var host = automation.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGenerateCaseReport>();
            services.AddSingleton<IGenerateCaseReport, RecordingImagePacks>();
        }));
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await SeedAcceptedCaseAsync(host);
        var engineerId = await SeedEngineerAsync(host, "report-replay");
        var generationId = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId);
        Guid artifactId;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await ContextAsync(scope))
        {
            var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            workflow.AssignedEngineerId = engineerId;
            await db.SaveChangesAsync();
            artifactId = await db.Set<GeneratedCaseArtifactEntity>()
                .Where(item => item.GenerationId == generationId).Select(item => item.Id).SingleAsync();
        }
        var generator = (RecordingImagePacks)host.Services.GetRequiredService<IGenerateCaseReport>();

        await RepeatsAsync(1, "Generated", new()
        {
            ["action"] = "generate_image_pack", ["operationKey"] = "mcp:pack-replay",
        });
        await RepeatsAsync(4, "Recorded", new()
        {
            ["action"] = "record_approval", ["operationKey"] = "mcp:approval-replay",
            ["artifactId"] = artifactId, ["reason"] = "Reviewed the report.",
        });
        Assert.Equal(1, generator.Calls);

        async Task RepeatsAsync(int rpcId, string outcome, Dictionary<string, object?> arguments)
        {
            arguments["caseId"] = caseId;
            arguments["expectedVersion"] = await GetWorkflowVersionAsync(host, caseId);
            JsonElement first;
            using (var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId, "pegasus_report_action", arguments)))
            {
                first = await ReadStructuredContentAsync(response);
            }
            Assert.Equal(outcome, first.GetProperty("outcome").GetString());
            Assert.False(first.GetProperty("isReplay").GetBoolean());
            var claims = await LeaseClaimsAsync(host, caseId);
            using (var response = await PostMcpAsync(
                client, token, ToolCallPayload(rpcId + 1, "pegasus_report_action", arguments)))
            {
                var repeat = await ReadStructuredContentAsync(response);
                Assert.True(repeat.GetProperty("isReplay").GetBoolean());
                Assert.Equal(outcome, repeat.GetProperty("outcome").GetString());
                Assert.Equal(generationId, repeat.GetProperty("generationId").GetGuid());
            }
            var changed = new Dictionary<string, object?>(arguments) { ["reason"] = "Another reason." };
            using (var response = await PostMcpAsync(
                client, token, ToolCallPayload(rpcId + 2, "pegasus_report_action", changed)))
            {
                Assert.Contains(DifferentInputs, await ReadErrorTextAsync(response), StringComparison.Ordinal);
            }
            Assert.Equal(claims, await LeaseClaimsAsync(host, caseId));
        }
    }

    private static WebApplicationFactory<Program> WithVehicleProviders(
        IntakeWebApplicationFactory factory, CountingHistory history) =>
        WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<VehicleLookupAvailability>();
            services.AddSingleton(VehicleLookupAvailability.DevelopmentOfflineReplay);
            services.RemoveAll<IVehicleHistoryCheckProvider>();
            services.AddSingleton<IVehicleHistoryCheckProvider>(history);
        }));

    /// <summary>An accepted Case whose missing material is due a chase.</summary>
    private static async Task<Guid> SeedChasedCaseAsync(WebApplicationFactory<Program> host)
    {
        var caseId = await SeedAcceptedCaseAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        var due = await db.CaseDueWork.SingleAsync(item => item.CaseId == caseId);
        due.MissingMaterialReason = "Waiting for images";
        due.State = nameof(CaseDueWorkState.Scheduled);
        await db.SaveChangesAsync();
        return caseId;
    }

    private static async Task<Dictionary<string, object?>> ArgumentsAsync(
        WebApplicationFactory<Program> host, Guid caseId, string action)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["caseId"] = caseId,
            ["expectedVersion"] = await GetWorkflowVersionAsync(host, caseId),
            ["operationKey"] = $"mcp:replay-{action}",
            ["action"] = action,
        };
        switch (action)
        {
            case "create_linked_replacement":
                arguments["reason"] = "Allocated to the wrong Principal.";
                arguments["replacementPrincipalCode"] = ReplacementCode;
                break;
            case "manual_chase":
                arguments["chaseChannel"] = "Phone";
                arguments["chaseRecipient"] = "The garage";
                arguments["chaseOutcome"] = "Images promised";
                break;
            default:
                await using (var scope = host.Services.CreateAsyncScope())
                await using (var db = await ContextAsync(scope))
                {
                    // A confirmed registration is the accepted one, else the extracted fact.
                    arguments["registration"] = await db.CaseDataFields.AsNoTracking()
                        .Where(item => item.WorkId == caseId
                            && item.FieldName == CaseDataFieldNames.VehicleRegistration
                            && (item.ValueKind == CaseDataCodes.Confirmed || item.ValueKind == CaseDataCodes.Fact))
                        .OrderBy(item => item.ValueKind)
                        .Select(item => item.Value)
                        .FirstAsync();
                }
                break;
        }
        return arguments;
    }

    private static async Task<long> LeaseClaimsAsync(WebApplicationFactory<Program> host, Guid caseId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        return await db.CaseWorkflows.AsNoTracking().Where(item => item.CaseId == caseId)
            .Select(item => item.EditLeaseGeneration).SingleAsync();
    }

    private static Task<PegasusDbContext> ContextAsync(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();

    private sealed class CountingHistory(VehicleHistoryCheckResult answer) : IVehicleHistoryCheckProvider
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(answer);
        }
    }

    /// <summary>
    /// Files an Images companion on the generation asked for, with the history
    /// row the store freezes for it, and draws nothing.
    /// </summary>
    private sealed class RecordingImagePacks(IDbContextFactory<PegasusDbContext> factory) : IGenerateCaseReport
    {
        public int Calls { get; private set; }

        public async Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(CaseReportArtifactKind.ImagePack, request.Kind);
            Assert.NotNull(request.CallerRequestHash);
            var generationId = request.TargetGenerationId!.Value;
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var report = await db.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                .SingleAsync(item => item.GenerationId == generationId, cancellationToken);
            db.Set<GeneratedCaseArtifactEntity>().Add(new()
            {
                Id = Guid.NewGuid(), GenerationId = generationId, Kind = nameof(CaseReportArtifactKind.ImagePack),
                State = nameof(CaseReportArtifactStatus.Confirmed), VersionId = report.VersionId,
                Sha256 = report.Sha256, OperationKey = request.OperationKey
            });
            db.ActionHistory.Add(DocumentActionHistory.Succeeded(
                "case", request.CaseId.ToString("D"), EfCaseReportGenerationStore.FrozenEventKind, request.Actor,
                DateTimeOffset.UtcNow, request.OperationKey, request.Reason,
                afterJson: CaseOperationReplay.WithCallerRequestHash(
                    DocumentActionHistory.Serialize(new { GenerationId = generationId }), request.CallerRequestHash)));
            await db.SaveChangesAsync(cancellationToken);
            return new(
                CaseReportGenerationOutcome.Generated,
                await EfCaseReportGenerationStore.LoadRecordAsync(db, request.CaseId, generationId, cancellationToken),
                []);
        }
    }
}
