using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AutomationEstimatePreviewIngressTests
{
    [Fact]
    public async Task DocumentPreviewUsesLiveEstimateAndRecordsOnlyDeliveredContent()
    {
        var pdf = IntakeTestEvidence.CreatePdf("Estimate for repair of the nearside door, including parts and labour.");
        var renderer = new StubRenderer(pdf);
        var presentations = new RecordingPresentations();
        var extractor = new StubPdfText();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IRenderCaseEstimateDocument>();
            services.AddSingleton<IRenderCaseEstimateDocument>(renderer);
            services.RemoveAll<IEstimateDocumentPresentationStore>();
            services.AddSingleton<IEstimateDocumentPresentationStore>(presentations);
            services.RemoveAll<IExtractPdfPageText>();
            services.AddSingleton<IExtractPdfPageText>(extractor);
        }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using (var response = await PostMcpAsync(client, token, ToolsListPayload(9)))
        {
            using var list = await ReadJsonRpcAsync(response);
            var tool = list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(item => item.GetProperty("name").GetString() == "pegasus_estimate_preview");
            Assert.Contains("Print Repair Spec", tool.GetProperty("description").GetString(), StringComparison.Ordinal);
        }
        var lease = await BeginEditAsync(client, token, caseId, 0, rpcId: 1);
        Guid estimateId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_estimate_save", new
        {
            caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:estimate-preview:create", reason = "Draft an estimate.", name = "Draft",
            lines = new[] { new { type = "new_part", description = "Door", price = 200m, quantity = 1 } }
        })))
            estimateId = (await ReadStructuredContentAsync(response)).GetProperty("estimate").GetProperty("estimateId").GetGuid();

        var versionBefore = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_estimate_preview", new
        {
            caseId, action = "document", fromVersion = new { estimateId, snapshotId = Guid.NewGuid() }
        })))
        {
            using var refusal = await ReadJsonRpcAsync(response);
            Assert.Contains("For document, omit snapshotId.", refusal.RootElement.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(0, renderer.Calls);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_estimate_preview", new
        {
            caseId, action = "document", fromVersion = new { estimateId }, maxInlineBytes = 1
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("Open it on the Case page.", result.GetProperty("notice").GetString());
        }
        Assert.Empty(presentations.Requests);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_estimate_preview", new
        {
            caseId, action = "document", fromVersion = new { estimateId }
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.True(result.GetProperty("contentIncluded").GetBoolean());
        }
        Assert.Equal(estimateId, Assert.Single(presentations.Requests).EstimateId);
        extractor.HeadingOnly = true;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_estimate_preview", new
        {
            caseId, action = "document", fromVersion = new { estimateId }
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("Open it on the Case page.", result.GetProperty("notice").GetString());
        }
        Assert.Single(presentations.Requests);
        Assert.Equal(versionBefore, await GetWorkflowVersionAsync(mcpFactory, caseId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_estimate_preview", new
        {
            caseId, action = "compare", fromVersion = new { estimateId }, toVersion = new { estimateId }
        })))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.True(!result.TryGetProperty("comparison", out var comparison) || comparison.ValueKind == JsonValueKind.Null);
        }
        using var refused = await PostMcpAsync(client, await RequestTokenAsync(client, "automation.cases"),
            ToolCallPayload(7, "pegasus_estimate_preview", new { caseId, action = "document", fromVersion = new { estimateId } }));
        await AssertScopeDeniedAsync(refused, AutomationMcp.AssessmentScope);
    }

    [Fact]
    public async Task IncompleteRateCardIsRefusedBeforeAnotherPersonsLease()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
            await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, 0, staff, Guid.NewGuid().ToString("N")), CancellationToken.None);
        }
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        foreach (var card in new[] { (Id: (Guid?)Guid.NewGuid(), Version: (long?)null), (Id: (Guid?)null, Version: (long?)1) })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(30, "pegasus_estimate_save", new
            {
                caseId, expectedVersion = 0, operationKey = "mcp:estimate-preview:unpaired-" + Guid.NewGuid().ToString("N"),
                reason = "Draft an estimate.", name = "Draft", rateCardId = card.Id, rateCardVersion = card.Version,
                lines = new[] { new { type = "new_part", description = "Door", price = 100m, quantity = 1 } }
            }));
            using var refusal = await ReadJsonRpcAsync(response);
            Assert.Contains("labour-rate card", refusal.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("case edit authority", refusal.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ScalingPreviewMatchesActAndDoesNotChangeTheCase()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        var lease = await BeginEditAsync(client, token, caseId, 0, rpcId: 10);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(11, "pegasus_assessment_update", new
        {
            caseId, expectedVersion = lease.CaseVersion, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:estimate-preview:value", reason = "Record the value.",
            fields = new Dictionary<string, string?> { [AssessmentVocabulary.ValueEngineer] = "1000" }
        })))
            _ = await ReadStructuredContentAsync(response);
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        Guid estimateId;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(12, "pegasus_estimate_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken,
            operationKey = "mcp:estimate-preview:scale-create", reason = "Draft an estimate.", name = "Draft",
            lines = new[] { new { type = "new_part", description = "Door", price = 1000m, quantity = 1 } }
        })))
            estimateId = (await ReadStructuredContentAsync(response)).GetProperty("estimate").GetProperty("estimateId").GetGuid();
        version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        Guid cardId;
        long cardVersion;
        decimal cardRate;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(23, "pegasus_estimate_list", new { caseId })))
        {
            var card = (await ReadStructuredContentAsync(response)).GetProperty("rateCards").EnumerateArray().First();
            cardId = card.GetProperty("id").GetGuid();
            cardVersion = card.GetProperty("version").GetInt64();
            cardRate = card.GetProperty("hourlyRate").GetDecimal();
        }
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var card = await db.LabourRateCards.SingleAsync(item => item.Id == cardId);
            card.PanelRate = 80m;
            await db.SaveChangesAsync();
            cardRate = 80m;
        }
        foreach (var supplementary in new object[]
        {
            new { ofSnapshotId = Guid.NewGuid(), reason = "estimate", explainOnReport = true },
            new { dismiss = true, ofSnapshotId = Guid.NewGuid() }
        })
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(16, "pegasus_estimate_save", new
            {
                caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken, estimateId,
                operationKey = "mcp:" + Guid.NewGuid().ToString("N"), reason = "Edit the estimate.", name = "Draft",
                lines = new[] { new { type = "new_part", description = "Door", price = 1000m, quantity = 1 } }, supplementary
            }));
            using var refused = await ReadJsonRpcAsync(response);
            Assert.Contains("ofSnapshotId", refused.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(17, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 70m,
            rateCardId = Guid.NewGuid(), rateCardVersion = 1
        })))
        {
            using var refused = await ReadJsonRpcAsync(response);
            Assert.Contains("The selected labour-rate card changed.", refused.RootElement.ToString(), StringComparison.Ordinal);
        }
        decimal previewGross;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(13, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 70m
        })))
        {
            var (content, structured) = await ReadToolResultAsync(response);
            AssertTextMatchesStructured(content, structured);
            var scaling = structured.GetProperty("scaling");
            previewGross = scaling.GetProperty("grossAfter").GetDecimal();
            var details = scaling.GetProperty("details");
            Assert.Equal("Registered", details.GetProperty("repairerVatStatus").GetString());
            Assert.Contains(details.GetProperty("vatCategories").EnumerateArray(), item => item.GetString() == "Parts");
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(15, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 70m,
            rateCardId = cardId, rateCardVersion = cardVersion,
            lines = new object[] { new { type = "new_part", description = "Door", price = 800m, quantity = 1 },
                new { type = "repair", description = "Repair wing", workUnits = 2m } }
        })))
        {
            var proposed = (await ReadStructuredContentAsync(response)).GetProperty("scaling");
            var expectedNet = 800m + 2m * cardRate;
            Assert.Equal(expectedNet + decimal.Round(expectedNet * 0.2m, 2, MidpointRounding.AwayFromZero),
                proposed.GetProperty("grossBefore").GetDecimal());
        }
        Assert.Equal(version, await GetWorkflowVersionAsync(mcpFactory, caseId));
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(14, "pegasus_estimate_act", new
        {
            caseId, estimateId, action = "scale", targetPercentOfValue = 70m,
            expectedVersion = version, editLeaseToken = lease.LeaseToken, operationKey = "mcp:estimate-preview:scale"
        })))
        {
            var actual = (await ReadStructuredContentAsync(response)).GetProperty("estimate").GetProperty("totals").GetProperty("gross").GetDecimal();
            Assert.Equal(previewGross, actual);
        }
        Guid beforeScaling;
        Guid otherSnapshot;
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(18, "pegasus_estimate_get", new { caseId, estimateId })))
        {
            var snapshots = (await ReadStructuredContentAsync(response)).GetProperty("snapshots").EnumerateArray().ToArray();
            beforeScaling = snapshots.Single(item => item.GetProperty("kind").GetString() == "BeforeScaling").GetProperty("snapshotId").GetGuid();
            otherSnapshot = snapshots.Single(item => item.GetProperty("kind").GetString() == "Scaled").GetProperty("snapshotId").GetGuid();
            var details = snapshots.Single(item => item.GetProperty("snapshotId").GetGuid() == beforeScaling).GetProperty("details");
            Assert.Equal("Registered", details.GetProperty("repairerVatStatus").GetString());
            Assert.Contains(details.GetProperty("vatCategories").EnumerateArray(), item => item.GetString() == "Parts");
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(19, "pegasus_estimate_preview", new
        {
            caseId, action = "compare", fromVersion = new { estimateId, snapshotId = beforeScaling }, toVersion = new { estimateId }
        })))
        {
            var (content, structured) = await ReadToolResultAsync(response);
            AssertTextMatchesStructured(content, structured);
            var comparison = structured.GetProperty("comparison");
            Assert.Equal(JsonValueKind.Object, comparison.ValueKind);
            Assert.NotEqual(0, comparison.GetProperty("changed").GetArrayLength());
            Assert.Equal("Automation", comparison.GetProperty("changed")[0].GetProperty("from").GetProperty("recordedByKind").GetString());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(22, "pegasus_estimate_preview", new
        {
            caseId, action = "compare", fromVersion = new { estimateId },
            toVersion = new { estimateId, snapshotId = Guid.NewGuid() }
        })))
        {
            using var refusal = await ReadJsonRpcAsync(response);
            Assert.Contains("The version was not found.", refusal.RootElement.ToString(), StringComparison.Ordinal);
        }
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var row = await db.CaseRepairSpecifications.SingleAsync(item => item.Id == estimateId);
            row.SupplementaryOfSnapshotId = beforeScaling;
            row.SupplementaryReason = "estimate";
            row.SupplementaryExplainOnReport = false;
            row.SupplementaryStatement = "Original supplementary statement.";
            await db.SaveChangesAsync();
        }
        version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(26, "pegasus_estimate_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken, estimateId,
            operationKey = "mcp:estimate-preview:wrong-basis", reason = "Edit the estimate.", name = "Draft",
            lines = new[] { new { type = "new_part", description = "Door", price = 900m, quantity = 1 } },
            supplementary = new { ofSnapshotId = otherSnapshot, reason = "dismantle", explainOnReport = true }
        })))
        {
            using var refusal = await ReadJsonRpcAsync(response);
            Assert.Contains("existing supplementary snapshot identifier", refusal.RootElement.ToString(), StringComparison.Ordinal);
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(20, "pegasus_estimate_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken, estimateId,
            operationKey = "mcp:estimate-preview:supplementary", reason = "Edit the estimate.", name = "Draft",
            rateCardId = cardId, rateCardVersion = cardVersion, regionalUplift = true,
            lines = new object[] { new { type = "new_part", description = "Door", price = 900m, quantity = 1 },
                new { type = "repair", description = "Repair wing", workUnits = 2m } },
            supplementary = new { ofSnapshotId = beforeScaling, reason = "dismantle", explainOnReport = true }
        })))
        {
            var estimate = (await ReadStructuredContentAsync(response)).GetProperty("estimate");
            Assert.Equal(80m, estimate.GetProperty("baseLabourRate").GetDecimal());
            Assert.Equal(92m, estimate.GetProperty("effectiveLabourRate").GetDecimal());
            var supplementary = estimate.GetProperty("supplementary");
            Assert.Equal(beforeScaling, supplementary.GetProperty("ofSnapshotId").GetGuid());
            Assert.Equal("dismantle", supplementary.GetProperty("reason").GetString());
            Assert.True(supplementary.GetProperty("explainOnReport").GetBoolean());
            var expectedNet = 900m + 2m * cardRate * 1.15m;
            var expectedGross = expectedNet + decimal.Round(expectedNet * 0.2m, 2, MidpointRounding.AwayFromZero);
            Assert.Contains(RepairSpecificationWording.Money(expectedGross), supplementary.GetProperty("statement").GetString());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(27, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 5000m,
            labourRate = 80m, regionalUplift = true
        })))
        {
            var scaling = (await ReadStructuredContentAsync(response)).GetProperty("scaling");
            Assert.Equal(92m, scaling.GetProperty("details").GetProperty("effectiveLabourRate").GetDecimal());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(24, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 5000m,
            labourRate = 90m
        })))
        {
            var scaling = (await ReadStructuredContentAsync(response)).GetProperty("scaling");
            Assert.Equal(90m, scaling.GetProperty("details").GetProperty("effectiveLabourRate").GetDecimal());
        }
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(25, "pegasus_estimate_preview", new
        {
            caseId, action = "scale", fromVersion = new { estimateId }, targetPercentOfValue = 70m,
            vatPercent = 101m
        })))
        {
            using var refusal = await ReadJsonRpcAsync(response);
            Assert.Contains("VAT", refusal.RootElement.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        version = await GetWorkflowVersionAsync(mcpFactory, caseId);
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_estimate_save", new
        {
            caseId, expectedVersion = version, editLeaseToken = lease.LeaseToken, estimateId,
            operationKey = "mcp:estimate-preview:dismiss", reason = "Edit the estimate.", name = "Draft",
            labourRate = 90m,
            lines = new[] { new { type = "new_part", description = "Door", price = 900m, quantity = 1 } },
            supplementary = new { dismiss = true }
        })))
        {
            var estimate = (await ReadStructuredContentAsync(response)).GetProperty("estimate");
            Assert.True(!estimate.TryGetProperty("supplementary", out var supplementary) || supplementary.ValueKind == JsonValueKind.Null);
            Assert.Equal(90m, estimate.GetProperty("baseLabourRate").GetDecimal());
            Assert.Equal(90m, estimate.GetProperty("effectiveLabourRate").GetDecimal());
            Assert.False(estimate.GetProperty("regionalUplift").GetBoolean());
        }
    }

    private static void AssertTextMatchesStructured(JsonElement content, JsonElement structured)
    {
        var block = Assert.Single(content.EnumerateArray());
        Assert.Equal("text", block.GetProperty("type").GetString());
        using var text = JsonDocument.Parse(block.GetProperty("text").GetString()!);
        Assert.True(JsonElement.DeepEquals(text.RootElement, structured));
    }

    private sealed class StubRenderer(byte[] pdf) : IRenderCaseEstimateDocument
    {
        public int Calls { get; private set; }
        public Task<RenderCaseEstimateDocumentResult> ExecuteAsync(Guid caseId, Guid estimateId, ActionActor actor, CancellationToken cancellationToken = default, CaseWorkSelector work = CaseWorkSelector.Current)
        {
            Calls++;
            return Task.FromResult(new RenderCaseEstimateDocumentResult(RenderCaseEstimateDocumentOutcome.Rendered,
                new("estimate.pdf", pdf, 1, new string('a', 64), EstimateDocumentContract.TemplateVersion, "test/1"), [], 1));
        }
    }

    private sealed class RecordingPresentations : IEstimateDocumentPresentationStore
    {
        public List<RecordEstimateDocumentPreviewRequest> Requests { get; } = [];
        public Task RecordPreviewedAsync(RecordEstimateDocumentPreviewRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class StubPdfText : IExtractPdfPageText
    {
        public bool HeadingOnly { get; set; }
        public Task<PdfTextExtraction?> ExtractAsync(ReadOnlyMemory<byte> content, int maximumCharacters,
            CancellationToken cancellationToken, Func<string, bool>? stopAfterPage = null, int fromPage = 1) =>
            Task.FromResult<PdfTextExtraction?>(new(1, [new(1, HeadingOnly ? "" : "Estimate for the repair.", HeadingOnly, false)]));

        public Task<ReadOnlyMemory<byte>?> RenderPageAsync(ReadOnlyMemory<byte> content, int pageNumber,
            int longestEdge, CancellationToken cancellationToken) => Task.FromResult<ReadOnlyMemory<byte>?>(null);
    }
}
