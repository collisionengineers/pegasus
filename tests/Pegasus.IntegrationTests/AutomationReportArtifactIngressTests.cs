using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Intake;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AutomationReportArtifactIngressTests
{
    [Fact]
    public async Task SelectedWorkOwnsTheArtifactAndStoredBytesUseTheExistingDocumentsUrl()
    {
        var artifacts = new RecordingArtifacts();
        var pdfReader = new TogglePdfReader();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGeneratedCaseArtifactStore>();
            services.AddScoped<IGeneratedCaseArtifactStore>(provider =>
                new TrackingArtifacts(provider.GetRequiredService<EfCaseReportGenerationStore>(), artifacts));
            services.RemoveAll<IReadLogicalDocumentVersion>();
            services.AddSingleton<IReadLogicalDocumentVersion>(artifacts);
            services.RemoveAll<IExtractPdfPageText>();
            services.AddSingleton<IExtractPdfPageText>(pdfReader);
        }));
        using var client = host.CreateClient();
        var all = await RequestTokenAsync(client, AllScopes);
        var caseId = await AutomationCaseLifecycleIngressTests.CreatePairedCaseAsync(host, client, all, CaseType.InspectionAndAudit);
        Guid auditId;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
            auditId = await db.CaseWorks.Where(item => item.CaseId == caseId && item.Id != caseId).Select(item => item.Id).SingleAsync();
        var first = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId, 1, caseId);
        var second = await AutomationCaseLifecycleIngressTests.SeedConfirmedAssessmentReportAsync(host, caseId, 2, auditId);
        Guid firstArtifact, secondArtifact, firstVersion, secondVersion, firstOccurrence;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var rows = await db.Set<GeneratedCaseArtifactEntity>().Where(item => item.GenerationId == first || item.GenerationId == second).ToArrayAsync();
            var a = rows.Single(item => item.GenerationId == first);
            var b = rows.Single(item => item.GenerationId == second);
            firstArtifact = a.Id; secondArtifact = b.Id;
            firstVersion = a.VersionId!.Value; secondVersion = b.VersionId!.Value;
            var versions = await db.Set<DocumentVersionEntity>().Where(item => item.Id == firstVersion || item.Id == secondVersion).ToArrayAsync();
            var sha = Convert.ToHexStringLower(SHA256.HashData(RecordingArtifacts.Bytes));
            foreach (var version in versions)
            {
                version.FileName = "report.pdf";
                version.MediaType = "application/pdf";
                version.ContentLength = RecordingArtifacts.Bytes.Length;
                version.Sha256 = sha;
                db.Set<DocumentOccurrenceEntity>().Add(new DocumentOccurrenceEntity
                {
                    Id = Guid.NewGuid(), CaseId = caseId, DocumentId = version.DocumentId, VersionId = version.Id,
                    Ordinal = version.Id == firstVersion ? 1 : 2, SemanticRole = DocumentSemanticRole.EngineerReport,
                    Source = DocumentSource.Generated, SourceOccurrenceIdentity = $"test:report:{version.Id:N}",
                    OperationKey = $"test:report:{version.Id:N}", RecordedAtUtc = DateTimeOffset.UtcNow
                });
            }
            a.Sha256 = sha; b.Sha256 = sha;
            await db.SaveChangesAsync();
            firstOccurrence = await db.Set<DocumentOccurrenceEntity>().Where(item => item.VersionId == firstVersion).Select(item => item.Id).SingleAsync();
        }
        var documents = await RequestTokenAsync(client, "automation.documents");
        using (var tools = await PostMcpAsync(client, documents, ToolsListPayload(0)))
        using (var json = await ReadJsonRpcAsync(tools))
        {
            var toolList = json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            var list = Assert.Single(toolList, item => item.GetProperty("name").GetString() == "pegasus_report_list");
            var description = list.GetProperty("description").GetString()!;
            Assert.Contains("readyToGenerate", description, StringComparison.Ordinal);
            Assert.Contains("notReadyReasons", description, StringComparison.Ordinal);
            Assert.Contains("generationVersion", description, StringComparison.Ordinal);
            Assert.Contains("pegasus_report_artifact_download", description, StringComparison.Ordinal);
            var download = Assert.Single(toolList, item => item.GetProperty("name").GetString() == "pegasus_report_artifact_download");
            Assert.Contains("Open report", download.GetProperty("description").GetString(), StringComparison.Ordinal);
            // A companion document does not wait for the report's filing.
            var action = Assert.Single(toolList, item => item.GetProperty("name").GetString() == "pegasus_report_action");
            const string companionGate = "whether or not its report's filing is confirmed yet";
            Assert.Contains(companionGate, action.GetProperty("description").GetString(), StringComparison.Ordinal);
            Assert.Contains(
                companionGate,
                action.GetProperty("inputSchema").GetProperty("properties").GetProperty("generationId")
                    .GetProperty("description").GetString(),
                StringComparison.Ordinal);
        }
        CaseReportReadinessResult expectedReadiness;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var inputs = await scope.ServiceProvider.GetRequiredService<ICaseReportSnapshotSource>()
                .GetAsync(caseId, ActionActor.Automation(ClientId), CaseWorkSelector.Primary, null, CancellationToken.None);
            Assert.NotNull(inputs);
            expectedReadiness = CaseReportReadiness.Evaluate(inputs.Readiness);
            Assert.False(expectedReadiness.IsReady);
            Assert.NotEmpty(expectedReadiness.Reasons);
        }
        using (var listed = await PostMcpAsync(client, documents, ToolCallPayload(1, "pegasus_report_list", new { caseId, work = "inspection" })))
        {
            var result = await ReadStructuredContentAsync(listed);
            var generation = Assert.Single(result.GetProperty("generations").EnumerateArray());
            Assert.Equal(first, generation.GetProperty("generationId").GetGuid());
            Assert.Equal(1, generation.GetProperty("generationVersion").GetInt64());
            Assert.Equal(expectedReadiness.IsReady, result.GetProperty("readyToGenerate").GetBoolean());
            Assert.Contains(result.GetProperty("notReadyReasons").EnumerateArray(),
                reason => reason.GetProperty("requirement").GetString() == expectedReadiness.Reasons[0].Requirement);
        }
        foreach (var (work, generation, artifact) in new[] { ("current", first, firstArtifact), ("inspection", second, secondArtifact) })
        {
            using var refused = await PostMcpAsync(client, documents, ToolCallPayload(2, "pegasus_report_artifact_download", new { caseId, work, generationId = generation, artifactId = artifact }));
            using var json = await ReadJsonRpcAsync(refused);
            Assert.Contains("The generation is not a report generation of this work.", json.RootElement.ToString(), StringComparison.Ordinal);
        }
        using (var refused = await PostMcpAsync(client, documents, ToolCallPayload(21, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = secondArtifact
        })))
        using (var json = await ReadJsonRpcAsync(refused))
            Assert.Contains("The generated artifact is unavailable.", json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, artifacts.Opens);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var large = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == firstVersion);
            large.ContentLength = AutomationMcpErrors.MaximumDocumentBytes + 1L;
            await db.SaveChangesAsync();
        }
        using (var large = await PostMcpAsync(client, documents, ToolCallPayload(22, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = firstArtifact
        })))
        {
            var result = await ReadStructuredContentAsync(large);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/documents/{firstOccurrence:D}/versions/{firstVersion:D}?caseId={caseId:D}", result.GetProperty("contentUrl").GetString());
        }
        Assert.Equal(0, artifacts.Opens);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var restored = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == firstVersion);
            restored.ContentLength = RecordingArtifacts.Bytes.Length;
            await db.SaveChangesAsync();
        }
        using (var tooSmall = await PostMcpAsync(client, documents, ToolCallPayload(23, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = firstArtifact, maxInlineBytes = 1
        })))
        {
            var result = await ReadStructuredContentAsync(tooSmall);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(0, artifacts.Records);
        }
        using (var beyond = await PostMcpAsync(client, documents, ToolCallPayload(24, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = firstArtifact, fromPage = 99
        })))
        using (var json = await ReadJsonRpcAsync(beyond))
        {
            Assert.Contains("fromPage 99 exceeds this PDF", json.RootElement.ToString(), StringComparison.Ordinal);
            Assert.Equal(0, artifacts.Records);
        }
        Assert.Equal(0, await DownloadHistoryCountAsync(host, caseId));
        using (var opened = await PostMcpAsync(client, documents, ToolCallPayload(3, "pegasus_report_artifact_download", new { caseId, work = "inspection", generationId = first, artifactId = firstArtifact })))
        {
            var result = await ReadStructuredContentAsync(opened);
            Assert.True(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal($"/automation/documents/{firstOccurrence:D}/versions/{firstVersion:D}?caseId={caseId:D}", result.GetProperty("contentUrl").GetString());
            Assert.Equal("Stored", result.GetProperty("filing").GetString());
        }
        Assert.Equal(3, artifacts.Opens);
        Assert.Equal(1, artifacts.Records);
        Assert.Equal(1, await DownloadHistoryCountAsync(host, caseId));
        using (var secondPage = await PostMcpAsync(client, documents, ToolCallPayload(31, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = firstArtifact, fromPage = 2
        })))
        using (var json = await ReadJsonRpcAsync(secondPage))
            Assert.Contains("Second report page", json.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(2, artifacts.Records);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", documents);
        using (var downloaded = await client.GetAsync($"/automation/documents/{firstOccurrence:D}/versions/{firstVersion:D}?caseId={caseId:D}"))
        {
            downloaded.EnsureSuccessStatusCode();
            Assert.Equal(RecordingArtifacts.Bytes, await downloaded.Content.ReadAsByteArrayAsync());
            Assert.NotNull(downloaded.Headers.ETag);
        }
        client.DefaultRequestHeaders.Authorization = null;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var pending = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == secondVersion);
            pending.CustodyStatus = DocumentCustodyStatus.Pending;
            var pendingArtifact = await db.Set<GeneratedCaseArtifactEntity>().SingleAsync(item => item.Id == secondArtifact);
            pendingArtifact.State = nameof(CaseReportArtifactStatus.Pending);
            pendingArtifact.Sha256 = null;
            await db.SaveChangesAsync();
        }
        using (var pending = await PostMcpAsync(client, documents, ToolCallPayload(4, "pegasus_report_artifact_download", new { caseId, generationId = second, artifactId = secondArtifact })))
        {
            var result = await ReadStructuredContentAsync(pending);
            Assert.Equal("BeingStored", result.GetProperty("filing").GetString());
            Assert.True(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("contentUrl").ValueKind);
        }
        Assert.Equal(5, artifacts.Opens);
        Assert.Equal(3, artifacts.Records);
        Assert.Equal(2, await DownloadHistoryCountAsync(host, caseId));
        using (var tooSmallPending = await PostMcpAsync(client, documents, ToolCallPayload(39, "pegasus_report_artifact_download", new
        {
            caseId, generationId = second, artifactId = secondArtifact, maxInlineBytes = 1
        })))
        {
            var result = await ReadStructuredContentAsync(tooSmallPending);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("Open it on the Case page.", result.GetProperty("notice").GetString());
        }
        Assert.Equal(6, artifacts.Opens);
        Assert.Equal(3, artifacts.Records);
        Assert.Equal(2, await DownloadHistoryCountAsync(host, caseId));
        pdfReader.Mode = 1;
        using (var unreadableScan = await PostMcpAsync(client, documents, ToolCallPayload(391, "pegasus_report_artifact_download", new
        {
            caseId, work = "inspection", generationId = first, artifactId = firstArtifact
        })))
        {
            var result = await ReadStructuredContentAsync(unreadableScan);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
        }
        Assert.Equal(3, artifacts.Records);
        Assert.Equal(2, await DownloadHistoryCountAsync(host, caseId));
        pdfReader.Mode = 2;
        using (var partialPending = await PostMcpAsync(client, documents, ToolCallPayload(392, "pegasus_report_artifact_download", new
        {
            caseId, generationId = second, artifactId = secondArtifact
        })))
        {
            var result = await ReadStructuredContentAsync(partialPending);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("Open it on the Case page.", result.GetProperty("notice").GetString());
        }
        Assert.Equal(3, artifacts.Records);
        Assert.Equal(2, await DownloadHistoryCountAsync(host, caseId));
        pdfReader.Mode = 0;
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var largePending = await db.Set<DocumentVersionEntity>().SingleAsync(item => item.Id == secondVersion);
            largePending.ContentLength = AutomationMcpErrors.MaximumDocumentBytes + 1L;
            await db.SaveChangesAsync();
        }
        using (var largePending = await PostMcpAsync(client, documents, ToolCallPayload(40, "pegasus_report_artifact_download", new
        {
            caseId, generationId = second, artifactId = secondArtifact
        })))
        {
            var result = await ReadStructuredContentAsync(largePending);
            Assert.False(result.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("contentUrl").ValueKind);
            Assert.Equal("Open it on the Case page.", result.GetProperty("notice").GetString());
        }
        Assert.Equal(8, artifacts.Opens);
        Assert.Equal(3, artifacts.Records);
        await using (var scope = host.Services.CreateAsyncScope())
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE CaseWorkflows SET State = {"ReportSent"} WHERE CaseId = {caseId}");
        using (var sent = await PostMcpAsync(client, documents, ToolCallPayload(41, "pegasus_report_list", new { caseId, work = "inspection" })))
            Assert.Equal(first, Assert.Single((await ReadStructuredContentAsync(sent)).GetProperty("generations").EnumerateArray()).GetProperty("generationId").GetGuid());
        var casesOnly = await RequestTokenAsync(client, "automation.cases");
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(5, "pegasus_report_artifact_download", new { caseId, generationId = first, artifactId = firstArtifact })))
            await AssertScopeDeniedAsync(refused, "automation.documents");
    }

    private static async Task<int> DownloadHistoryCountAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, Guid caseId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        return await db.CaseWorkflowEvents.CountAsync(item => item.CaseId == caseId
            && item.EventType == CaseReportPresentationEvents.ArtifactDownloaded);
    }

    private sealed class TrackingArtifacts(EfCaseReportGenerationStore store, RecordingArtifacts counts) : IGeneratedCaseArtifactStore
    {
        public Task<LogicalDocumentContent> OpenAsync(ActionActor actor, Guid caseId, Guid generationId, Guid artifactId, CancellationToken cancellationToken) =>
            store.OpenAsync(actor, caseId, generationId, artifactId, cancellationToken);

        public async Task<LogicalDocumentContent> OpenForDeliveryAsync(ActionActor actor, Guid caseId, Guid generationId, Guid artifactId, CancellationToken cancellationToken)
        {
            counts.Opens++;
            return await store.OpenForDeliveryAsync(actor, caseId, generationId, artifactId, cancellationToken);
        }

        public async Task RecordDeliveredAsync(ActionActor actor, Guid caseId, Guid generationId, Guid artifactId, CancellationToken cancellationToken)
        {
            counts.Records++;
            await store.RecordDeliveredAsync(actor, caseId, generationId, artifactId, cancellationToken);
        }
    }

    private sealed class RecordingArtifacts : IReadLogicalDocumentVersion
    {
        public static readonly byte[] Bytes = IntakeTestEvidence.CreateMultiPagePdf("First report page " + new string('A', 100), "Second report page " + new string('B', 100));
        public int Opens { get; set; }
        public int Records { get; set; }

        public Task<LogicalDocumentContent> OpenAsync(ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new LogicalDocumentContent(new MemoryStream(Bytes), request.DocumentId, request.VersionId,
                request.IntakeAssetId, Convert.ToHexStringLower(SHA256.HashData(Bytes)), Bytes.Length, "report.pdf", "application/pdf"));
    }

    private sealed class TogglePdfReader : IExtractPdfPageText
    {
        private readonly PdfPigPageTextExtractor inner = new();
        public int Mode { get; set; }

        public Task<PdfTextExtraction?> ExtractAsync(ReadOnlyMemory<byte> content, int maximumCharacters,
            CancellationToken cancellationToken, Func<string, bool>? stopAfterPage = null, int fromPage = 1) =>
            Mode switch
            {
                1 => Task.FromResult<PdfTextExtraction?>(new(1, [new(1, "", true, false)])),
                2 => Task.FromResult<PdfTextExtraction?>(new(2, [new(1, "Readable report page", false, false), new(2, "", false, true)])),
                _ => inner.ExtractAsync(content, maximumCharacters, cancellationToken, stopAfterPage, fromPage)
            };

        public Task<ReadOnlyMemory<byte>?> RenderPageAsync(ReadOnlyMemory<byte> content, int pageNumber,
            int longestEdge, CancellationToken cancellationToken) =>
            Mode == 0 ? inner.RenderPageAsync(content, pageNumber, longestEdge, cancellationToken)
                : Task.FromResult<ReadOnlyMemory<byte>?>(null);
    }
}
