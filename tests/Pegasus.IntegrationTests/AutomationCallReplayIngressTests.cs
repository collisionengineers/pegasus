using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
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
        var (generationId, artifactId) = await SeedReportWithEngineerAsync(host, caseId);
        var generator = (RecordingImagePacks)host.Services.GetRequiredService<IGenerateCaseReport>();

        var made = await RepeatsAsync(host, client, token, caseId, 1, "Generated", new()
        {
            ["action"] = "generate_image_pack", ["operationKey"] = "mcp:pack-replay",
        });
        var approved = await RepeatsAsync(host, client, token, caseId, 4, "Recorded", new()
        {
            ["action"] = "record_approval", ["operationKey"] = "mcp:approval-replay",
            ["artifactId"] = artifactId, ["reason"] = "Reviewed the report.",
        });
        Assert.Equal(generationId, made.GetProperty("generationId").GetGuid());
        Assert.Equal(generationId, approved.GetProperty("generationId").GetGuid());
        Assert.Equal(1, generator.Calls);
    }

    /// <summary>
    /// A report act sent again while the first call is still drawing waits for it: the identical
    /// call is answered from what the first made and a changed one is refused, so the document is
    /// drawn once.
    /// </summary>
    [Fact]
    public async Task AReportActSentAgainWhileTheFirstIsDrawingWaitsForItAndDrawsNothing()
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
        await SeedReportWithEngineerAsync(host, caseId);
        var generator = (RecordingImagePacks)host.Services.GetRequiredService<IGenerateCaseReport>();
        var drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        generator.Drawing = () =>
        {
            drawing.TrySetResult();
            return finish.Task;
        };
        var arguments = new Dictionary<string, object?>
        {
            ["caseId"] = caseId, ["expectedVersion"] = await GetWorkflowVersionAsync(host, caseId),
            ["action"] = "generate_image_pack", ["operationKey"] = "mcp:pack-in-flight",
        };
        var changed = new Dictionary<string, object?>(arguments) { ["reason"] = "Another reason." };

        var first = PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_report_action", arguments));
        Task<HttpResponseMessage> again;
        Task<HttpResponseMessage> other;
        try
        {
            await drawing.Task.WaitAsync(TimeSpan.FromSeconds(30));
            again = PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_report_action", arguments));
            other = PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_report_action", changed));
            await WaitForHeldCallsAsync(host, 2);
        }
        finally
        {
            finish.TrySetResult();
        }

        using var firstResponse = await first;
        using var againResponse = await again;
        using var otherResponse = await other;
        var made = await ReadStructuredContentAsync(firstResponse);
        var repeat = await ReadStructuredContentAsync(againResponse);
        Assert.Equal("Generated", made.GetProperty("outcome").GetString());
        Assert.False(made.GetProperty("isReplay").GetBoolean());
        Assert.Equal("Generated", repeat.GetProperty("outcome").GetString());
        Assert.True(repeat.GetProperty("isReplay").GetBoolean());
        Assert.Contains(DifferentInputs, await ReadErrorTextAsync(otherResponse), StringComparison.Ordinal);
        Assert.Equal(1, generator.Calls);
    }

    /// <summary>
    /// Each repeat is read before the evidence is: the link is answered once the Case is Report
    /// sent, and the unlink, which named no evidence, once the Case has none.
    /// </summary>
    [Fact]
    public async Task ARepeatedLinkOrUnlinkOfSentEvidenceIsAnsweredFromItsRecord()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = host.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var caseId = await SeedAcceptedCaseAsync(host);
        var generationId = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId);
        var evidenceId = await SeedDetectedReportEmailAsync(host, caseId, generationId);

        var linked = await RepeatsAsync(host, client, token, caseId, 1, "Recorded", new()
        {
            ["action"] = "link_sent_evidence", ["operationKey"] = "mcp:link-replay",
            ["evidenceId"] = evidenceId, ["reason"] = "This e-mail carried the report.",
        });
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), linked.GetProperty("state").GetString());
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        // Evidence is unlinked only from With Engineer.
        await db.CaseWorkflows.Where(item => item.CaseId == caseId).ExecuteUpdateAsync(update =>
            update.SetProperty(item => item.State, nameof(CaseLifecycleState.ReportPreparation)));

        await RepeatsAsync(host, client, token, caseId, 4, "Recorded", new()
        {
            ["action"] = "unlink_sent_evidence", ["operationKey"] = "mcp:unlink-replay",
            ["reason"] = "It carried another report.",
        });
        Assert.Null(await db.CaseWorkflows.AsNoTracking().Where(item => item.CaseId == caseId)
            .Select(item => item.ReportSentEvidenceId).SingleAsync());
        foreach (var eventType in new[] { "report_evidence_linked", "report_evidence_unlinked" })
        {
            Assert.Equal(1, await db.CaseWorkflowEvents.CountAsync(item =>
                item.CaseId == caseId && item.EventType == eventType));
        }
    }

    /// <summary>
    /// Makes one report act, repeats it and sends its key with another reason: the repeat answers
    /// the same outcome with no lease claimed, and the changed call is refused. Returns the repeat.
    /// </summary>
    private static async Task<JsonElement> RepeatsAsync(
        WebApplicationFactory<Program> host, HttpClient client, string token, Guid caseId,
        int rpcId, string outcome, Dictionary<string, object?> arguments)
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

        JsonElement repeat;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId + 1, "pegasus_report_action", arguments)))
        {
            repeat = await ReadStructuredContentAsync(response);
        }
        Assert.Equal(outcome, repeat.GetProperty("outcome").GetString());
        Assert.True(repeat.GetProperty("isReplay").GetBoolean());
        Assert.Equal(first.GetProperty("caseVersion").GetInt64(), repeat.GetProperty("caseVersion").GetInt64());

        var changed = new Dictionary<string, object?>(arguments) { ["reason"] = "Another reason." };
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(rpcId + 2, "pegasus_report_action", changed)))
        {
            Assert.Contains(DifferentInputs, await ReadErrorTextAsync(response), StringComparison.Ordinal);
        }
        Assert.Equal(claims, await LeaseClaimsAsync(host, caseId));
        return repeat;
    }

    /// <summary>Returns once this many calls wait for the one that holds their operation key.</summary>
    private static async Task WaitForHeldCallsAsync(WebApplicationFactory<Program> host, int calls)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (await db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS [Value] FROM sys.dm_tran_locks
            WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT'
                AND resource_database_id = DB_ID()
            """).SingleAsync() < calls)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The calls did not wait for the first one.");
            await Task.Delay(25);
        }
    }

    /// <summary>The Case With Engineer and its confirmed report: the generation and the report's artifact.</summary>
    private static async Task<(Guid GenerationId, Guid ArtifactId)> SeedReportWithEngineerAsync(
        WebApplicationFactory<Program> host, Guid caseId)
    {
        var engineerId = await AutomationCaseLifecycleIngressTests.SeedEngineerAsync(host, "report-replay");
        var generationId = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId);
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.State = nameof(CaseLifecycleState.ReportPreparation);
        workflow.AssignedEngineerId = engineerId;
        await db.SaveChangesAsync();
        return (generationId, await db.Set<GeneratedCaseArtifactEntity>()
            .Where(item => item.GenerationId == generationId).Select(item => item.Id).SingleAsync());
    }

    /// <summary>
    /// The Case With Engineer, and a detected Sent e-mail that carried its report: the send, the
    /// mailbox it left from and the evidence the Sent poll retained, linked to nothing.
    /// </summary>
    private static async Task<Guid> SeedDetectedReportEmailAsync(
        WebApplicationFactory<Program> host, Guid caseId, Guid generationId)
    {
        const string Address = "replay-reports@collisionengineers.example";
        const string SentItem = "replay-sent-item";
        const string RetentionKey = "retain-replay-evidence";
        var now = DateTimeOffset.UtcNow;
        var evidenceId = Guid.NewGuid();
        var mailboxId = Guid.NewGuid();
        var poll = ActionActor.SystemWorker("approved-mailbox-evidence-ingestion");
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await ContextAsync(scope);
        var workflow = await db.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
        workflow.State = nameof(CaseLifecycleState.ReportPreparation);
        db.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(), CaseId = caseId, EventType = "state_ReportPreparation",
            ActorKind = poll.Kind.ToString(), ActorSubjectId = poll.SubjectId, ActorRolesJson = "[]",
            OperationKey = "seed-with-engineer", RequestHash = new string('0', 64), Reason = "Seeded.",
            OccurredAtUtc = now.AddMinutes(-10), BeforeVersion = workflow.Version, AfterVersion = workflow.Version + 1,
        });
        workflow.Version++;
        db.ApprovedMailboxes.Add(new()
        {
            Id = mailboxId, Address = Address, AllowOutgoing = true, MailboxIdentity = "replay-reports-mailbox",
            SentFolderIdentity = "sent", ActivatedAtUtc = now.AddDays(-1), MailboxGeneration = 1, Version = 1,
        });
        db.Set<StaffMailSendOperationEntity>().Add(new()
        {
            Id = Guid.NewGuid(), ActorKind = ActorKind.Automation, ActorSubjectId = ClientId, MailboxId = mailboxId,
            MailboxGeneration = 1, OperationKey = "seed-report-send", PayloadHash = new string('A', 64),
            Purpose = StaffMailPurpose.CaseReport, ContextId = generationId, ContextVersion = 1,
            ComposeMode = StaffMailComposeMode.New, RecipientsJson = "{}", Subject = "Report", Body = "Body",
            AttachmentsJson = "[]", State = StaffMailState.Sent, CorrelationMarker = "seed-report-send",
            CreatedAtUtc = now.AddMinutes(-6), RequestedAtUtc = now.AddMinutes(-6),
            ObservedSentImmutableMessageId = SentItem, ObservedSentAtUtc = now.AddMinutes(-4), Version = 1,
            ConcurrencyToken = Guid.NewGuid(),
        });
        db.CaseReportSentEvidence.Add(new()
        {
            Id = evidenceId, MailboxIdentity = Address, SentFolderIdentity = "sent", ImmutableItemIdentity = SentItem,
            InternetMessageIdentity = "<replay@example.invalid>", ConversationIdentity = "replay-conversation",
            ReplyChainIdentity = "replay-chain", SourceOccurrenceIdentity = "replay-occurrence",
            SourceSha256 = new string('d', 64), MimeSha256 = new string('e', 64),
            SentAtUtc = now.AddMinutes(-5), DiscoveredAtUtc = now.AddMinutes(-4),
            DiscoveredByKind = poll.Kind.ToString(), DiscoveredBySubjectId = poll.SubjectId,
            RetentionOperationKey = RetentionKey, RetentionRequestHash = new string('f', 64),
        });
        db.ActionHistory.Add(DocumentActionHistory.Succeeded(
            "report_sent_evidence", evidenceId.ToString("D"), "report_sent_evidence_retained", poll,
            now.AddMinutes(-4), RetentionKey));
        await db.SaveChangesAsync();
        return evidenceId;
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
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        /// <summary>Runs where the document would be drawn, before anything is recorded.</summary>
        public Func<Task>? Drawing { get; set; }

        public async Task<CaseReportGenerationResult> ExecuteAsync(
            GenerateCaseReportRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            Assert.Equal(CaseReportArtifactKind.ImagePack, request.Kind);
            Assert.NotNull(request.CallerRequestHash);
            if (Drawing is not null)
            {
                await Drawing();
            }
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
