using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Mcp;
using SkiaSharp;

namespace Pegasus.IntegrationTests;

/// <summary>
/// MCP-04 caller evidence: document add and download through the gated /mcp
/// host, with the download handed back as native MCP content (a text block,
/// an image block, PDF page text) rather than base64. Ingress gate, token and
/// inventory stay in <see cref="AutomationMcpIngressTests"/>.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationDocumentIngressTests
{
    [Fact]
    public async Task AddAndDownloadOverHttpReplayAndAttributeHistory()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var (caseVersion, leaseToken) = await AutomationMcpTestSupport.BeginEditAsync(
            client,
            token,
            caseId,
            expectedVersion: 0,
            rpcId: 41);
        var content = "mcp-04 document fixture"u8.ToArray();
        const string operationKey = "mcp:document-add-success";

        Guid occurrenceId;
        Guid versionId;
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AddPayload(41, caseId, content, "Other", caseVersion, leaseToken, operationKey)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var structured = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.False(structured.GetProperty("isReplay").GetBoolean());
            occurrenceId = structured.GetProperty("occurrenceId").GetGuid();
            versionId = structured.GetProperty("versionId").GetGuid();
            Assert.Equal("instruction.txt", structured.GetProperty("fileName").GetString());
            Assert.False(string.IsNullOrWhiteSpace(structured.GetProperty("sha256").GetString()));
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_document_add'
              AND Outcome = N'Succeeded'
              AND ActorSubjectId = N'pegasus-automation'
            """));

        using (var replay = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AddPayload(42, caseId, content, "Other", caseVersion, leaseToken, operationKey)))
        {
            var structured = await AutomationMcpTestSupport.ReadStructuredContentAsync(replay);
            Assert.True(structured.GetProperty("isReplay").GetBoolean());
            Assert.Equal(occurrenceId, structured.GetProperty("occurrenceId").GetGuid());
            Assert.Equal(versionId, structured.GetProperty("versionId").GetGuid());
        }

        // A small text file comes back as its text, in a block the client shows
        // its model; the structured half carries identity, size, hash and URL.
        using (var download = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                43,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(download);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("text/plain", structured.GetProperty("mediaType").GetString());
            Assert.Equal(content.Length, structured.GetProperty("contentLength").GetInt64());
            Assert.True(
                !structured.TryGetProperty("contentBase64", out _),
                "Content never travels as base64 in the structured result.");
            Assert.Contains(
                blocks.EnumerateArray(),
                block => block.GetProperty("type").GetString() == "text"
                    && block.GetProperty("text").GetString() == "mcp-04 document fixture");
        }

        using (var oversize = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                44,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId, maxInlineBytes = 1 })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(oversize);
            Assert.False(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.DoesNotContain(
                blocks.EnumerateArray(),
                block => block.GetProperty("type").GetString() != "text");
            Assert.Contains(
                "exceeds the inline limit",
                structured.GetProperty("notice").GetString(),
                StringComparison.Ordinal);
            var contentUrl = structured.GetProperty("contentUrl").GetString();
            Assert.False(string.IsNullOrWhiteSpace(contentUrl));
            using var streamRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
            streamRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            streamRequest.Headers.Range = new RangeHeaderValue(0, 2);
            using var streamed = await client.SendAsync(streamRequest);
            Assert.Equal(HttpStatusCode.PartialContent, streamed.StatusCode);
            Assert.Equal(content[..3], await streamed.Content.ReadAsByteArrayAsync());

            using var unauthenticated = await client.GetAsync(contentUrl);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            var wrongScopeToken = await AutomationMcpTestSupport.RequestTokenAsync(
                client, AutomationMcp.CasesScope);
            using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
            wrongScopeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wrongScopeToken);
            using var wrongScope = await client.SendAsync(wrongScopeRequest);
            Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        }

        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_document_download'
              AND Outcome = N'Succeeded'
              AND ActorSubjectId = N'pegasus-automation'
            """));

        // Recreate a filing from before the type was withdrawn. The connector
        // can still answer that original request, even with a lease token.
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var occurrence = await db.Set<DocumentOccurrenceEntity>().SingleAsync(item => item.Id == occurrenceId);
            occurrence.SemanticRole = DocumentSemanticRole.EngineerReport;
            await db.SaveChangesAsync();
        }
        using var previous = await AutomationMcpTestSupport.PostMcpAsync(
            client, token, AddPayload(45, caseId, content, "EngineerReport", caseVersion, leaseToken, operationKey));
        var earlier = await AutomationMcpTestSupport.ReadStructuredContentAsync(previous);
        Assert.True(earlier.GetProperty("isReplay").GetBoolean());
        Assert.Equal(occurrenceId, earlier.GetProperty("occurrenceId").GetGuid());
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("failed", false)]
    [InlineData("pending", true)]
    public async Task AddRecordsPendingWhenCaseBoxFolderIsNotReadyAndReconcilesOnceConfirmed(
        string initialCustodyState, bool failFirstStaging)
    {
        using var box = new PendingCaseBoxHandler();
        var boxClient = CreateBoxClient(box);
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDocumentContentStore>();
                services.AddSingleton<IDocumentContentStore>(_ => new BoxDocumentContentStore(boxClient));
                if (failFirstStaging)
                {
                    services.RemoveAll<IIntakeQuarantineArtifactStore>();
                    services.AddSingleton<IIntakeQuarantineArtifactStore, MismatchedStagingStore>();
                }
            }));
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(
            mcpFactory,
            completeness: new(true, false));
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE Cases SET CustodyRootRemoteId = NULL, CustodyState = N'{initialCustodyState}', CustodyConfirmedAtUtc = NULL WHERE Id = '{caseId:D}'");

        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var caseVersion = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        var png = GreyPixelPng();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(png));
        var operationKey = $"mcp:add-no-folder-{initialCustodyState}";
        var uploadId = await StageSinglePartUploadAsync(
            client, token, png, sha256, $"mcp:upload-no-folder-{initialCustodyState}");
        var addArguments = new
        {
            caseId,
            fileName = "rear.png",
            mediaType = "image/png",
            semanticRole = "Image",
            expectedCaseVersion = caseVersion,
            operationKey,
            uploadId
        };

        if (failFirstStaging)
        {
            var staging = Assert.IsType<MismatchedStagingStore>(
                mcpFactory.Services.GetRequiredService<IIntakeQuarantineArtifactStore>());
            staging.FailNext = true;
            using var failed = await AutomationMcpTestSupport.PostMcpAsync(
                client, token, AutomationMcpTestSupport.ToolCallPayload(60, "pegasus_document_add", addArguments));
            Assert.Contains(new IntakeArtifactIntegrityException().Message,
                await AutomationMcpTestSupport.ReadErrorTextAsync(failed), StringComparison.Ordinal);
            Assert.Equal(caseVersion, await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId));
            Assert.Equal(0, await CaseDocumentRowsAsync(factory, caseId));
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseTokenHash IS NULL"));
        }

        Guid occurrenceId;
        Guid versionId;
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(61, "pegasus_document_add", addArguments)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var added = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.False(added.GetProperty("isReplay").GetBoolean());
            Assert.Equal("Pending", added.GetProperty("custodyState").GetString());
            Assert.Equal("rear.png", added.GetProperty("fileName").GetString());
            Assert.Equal(sha256, added.GetProperty("sha256").GetString(), ignoreCase: true);
            Assert.Equal(png.Length, added.GetProperty("contentLength").GetInt64());
            occurrenceId = added.GetProperty("occurrenceId").GetGuid();
            versionId = added.GetProperty("versionId").GetGuid();
        }

        Assert.Equal(0, box.FileCount);
        Assert.Equal("Pending", await database.ScalarAsync<string>(
            $"SELECT CustodyStatus FROM DocumentVersions WHERE Id = '{versionId:D}'"));
        Assert.False(string.IsNullOrWhiteSpace(await database.ScalarAsync<string>(
            $"SELECT PendingContentStorageKey FROM DocumentVersions WHERE Id = '{versionId:D}'")));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT CAST(ImagesComplete AS int) FROM Cases WHERE Id = '{caseId:D}'"));

        async Task AssertReplayAsync(int requestId, long version, string custody)
        {
            using var response = await AutomationMcpTestSupport.PostMcpAsync(
                client, token, AutomationMcpTestSupport.ToolCallPayload(
                    requestId, "pegasus_document_add", addArguments with { expectedCaseVersion = version }));
            var replayed = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.True(replayed.GetProperty("isReplay").GetBoolean());
            Assert.Equal(custody, replayed.GetProperty("custodyState").GetString());
            Assert.Equal(occurrenceId, replayed.GetProperty("occurrenceId").GetGuid());
            Assert.Equal(versionId, replayed.GetProperty("versionId").GetGuid());
        }

        var pendingVersion = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        Assert.Equal(caseVersion + 1, pendingVersion);
        await AssertReplayAsync(62, caseVersion, "Pending");
        await AssertReplayAsync(63, pendingVersion, "Pending");
        using (var changed = await AutomationMcpTestSupport.PostMcpAsync(
            client, token, AutomationMcpTestSupport.ToolCallPayload(
                64, "pegasus_document_add", addArguments with { fileName = "different.png" })))
        {
            Assert.Contains("reused with different content or metadata",
                await AutomationMcpTestSupport.ReadErrorTextAsync(changed), StringComparison.Ordinal);
        }

        // Sweep while the Case still has no Box folder retains with CaseRootUnavailable.
        var sweepClock = new MutableClock(
            DateTimeOffset.UtcNow + PendingCustodyRetryPolicy.InlineFilingGrace + TimeSpan.FromMinutes(1));
        await using (var waitingScope = mcpFactory.Services.CreateAsyncScope())
        {
            var waiting = await CreateReconciler(waitingScope.ServiceProvider, sweepClock)
                .ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(1, waiting.Retained);
            Assert.Equal(0, waiting.Confirmed);
        }

        // Once the Case's Box folder is confirmed, reconciliation files the version and completes images.
        await database.ExecuteAsync(
            $"UPDATE Cases SET CustodyRootRemoteId = N'case-root', CustodyState = N'confirmed', CustodyConfirmedAtUtc = SYSUTCDATETIME() WHERE Id = '{caseId:D}'");
        sweepClock.Advance(TimeSpan.FromMinutes(2));
        await using (var confirmScope = mcpFactory.Services.CreateAsyncScope())
        {
            var reconciled = await CreateReconciler(confirmScope.ServiceProvider, sweepClock)
                .ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(0, reconciled.Failures);
        }

        Assert.Equal(1, box.FileCount);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT CustodyStatus FROM DocumentVersions WHERE Id = '{versionId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentVersions WHERE Id = '{versionId:D}' AND PendingContentStorageKey IS NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT CAST(ImagesComplete AS int) FROM Cases WHERE Id = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM CaseWorkflowEvents
            WHERE CaseId = '{caseId:D}'
              AND EventType = N'{EfDocumentCustodyStore.ImagesCompletedFromAddedImageEventKind}'
            """));

        var confirmedVersion = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        Assert.Equal(pendingVersion + 1, confirmedVersion);
        await AssertReplayAsync(65, caseVersion, "Confirmed");
        await AssertReplayAsync(66, confirmedVersion, "Confirmed");

        // Only the original write and any failed staging attempt needed edit authority.
        Assert.Equal(failFirstStaging ? 2 : 1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseEditLeaseOperations WHERE CaseId = '{caseId:D}' AND OperationKind = N'claim'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseTokenHash IS NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, box.FileCount);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentVersions v JOIN CaseDocuments d ON d.Id = v.DocumentId WHERE d.CaseId = '{caseId:D}'"));

        using var download = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                67,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId }));
        var (_, downloadStructured) = await AutomationMcpTestSupport.ReadToolResultAsync(download);
        Assert.True(downloadStructured.GetProperty("contentIncluded").GetBoolean());
        Assert.Equal(sha256, downloadStructured.GetProperty("sha256").GetString(), ignoreCase: true);
        using var originalRequest = new HttpRequestMessage(
            HttpMethod.Get,
            downloadStructured.GetProperty("contentUrl").GetString());
        originalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var originalResponse = await client.SendAsync(originalRequest);
        Assert.Equal(HttpStatusCode.OK, originalResponse.StatusCode);
        Assert.Equal(png, await originalResponse.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task FilesOnFirstReadySweep()
    {
        using var box = new PendingCaseBoxHandler();
        var boxClient = CreateBoxClient(box);
        var sweepClock = new MutableClock(DateTimeOffset.UtcNow);
        using var factory = new IntakeWebApplicationFactory(sweepClock);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDocumentContentStore>();
                services.AddSingleton<IDocumentContentStore>(_ => new BoxDocumentContentStore(boxClient));
            }));
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(
            mcpFactory,
            completeness: new(true, false));
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE Cases SET CustodyRootRemoteId = NULL, CustodyState = N'pending', CustodyConfirmedAtUtc = NULL WHERE Id = '{caseId:D}'");

        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var caseVersion = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        var png = GreyPixelPng();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(png));
        var operationKey = $"mcp:early-filing-{Guid.NewGuid():N}";
        var uploadId = await StageSinglePartUploadAsync(
            client, token, png, sha256, $"mcp:upload-early-{Guid.NewGuid():N}");
        var addArguments = new
        {
            caseId,
            fileName = "rear.png",
            mediaType = "image/png",
            semanticRole = "Image",
            expectedCaseVersion = caseVersion,
            operationKey,
            uploadId
        };

        Guid occurrenceId;
        Guid versionId;
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(161, "pegasus_document_add", addArguments)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var added = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.False(added.GetProperty("isReplay").GetBoolean());
            Assert.Equal("Pending", added.GetProperty("custodyState").GetString());
            occurrenceId = added.GetProperty("occurrenceId").GetGuid();
            versionId = added.GetProperty("versionId").GetGuid();
        }

        Assert.Equal(0, box.FileCount);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT CAST(CanFileBeforeInlineGrace AS int) FROM DocumentVersions WHERE Id = '{versionId:D}'"));

        // Still inside grace and before the folder arrives: candidate is skipped without consuming early proof.
        sweepClock.Advance(TimeSpan.FromSeconds(30));
        await using (var missingScope = mcpFactory.Services.CreateAsyncScope())
        {
            var waiting = await CreateReconciler(missingScope.ServiceProvider, sweepClock)
                .ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(0, waiting.Candidates);
        }
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT CAST(CanFileBeforeInlineGrace AS int) FROM DocumentVersions WHERE Id = '{versionId:D}'"));

        // Once the Case folder arrives, the next sweep inside grace files it immediately.
        await database.ExecuteAsync(
            $"UPDATE Cases SET CustodyRootRemoteId = N'case-root', CustodyState = N'confirmed', CustodyConfirmedAtUtc = SYSUTCDATETIME() WHERE Id = '{caseId:D}'");
        sweepClock.Advance(TimeSpan.FromSeconds(15));
        await using (var confirmScope = mcpFactory.Services.CreateAsyncScope())
        {
            var reconciled = await CreateReconciler(confirmScope.ServiceProvider, sweepClock)
                .ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(0, reconciled.Failures);
        }

        Assert.Equal(1, box.FileCount);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT CustodyStatus FROM DocumentVersions WHERE Id = '{versionId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT CAST(CanFileBeforeInlineGrace AS int) FROM DocumentVersions WHERE Id = '{versionId:D}'"));

        using (var replayResponse = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(162, "pegasus_document_add", addArguments)))
        {
            var replayed = await AutomationMcpTestSupport.ReadStructuredContentAsync(replayResponse);
            Assert.True(replayed.GetProperty("isReplay").GetBoolean());
            Assert.Equal("Confirmed", replayed.GetProperty("custodyState").GetString());
            Assert.Equal(occurrenceId, replayed.GetProperty("occurrenceId").GetGuid());
            Assert.Equal(versionId, replayed.GetProperty("versionId").GetGuid());
        }
        Assert.Equal(1, box.FileCount);
    }

    [Fact]
    public async Task ConfirmingASupersededPendingImageDoesNotCompleteTheCasesImages()
    {
        using var box = new PendingCaseBoxHandler();
        var boxClient = CreateBoxClient(box);
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDocumentContentStore>();
                services.AddSingleton<IDocumentContentStore>(_ => new BoxDocumentContentStore(boxClient));
            }));
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(
            mcpFactory, completeness: new(true, false));
        var database = await factory.DatabaseAsync;
        await database.ExecuteAsync(
            $"UPDATE Cases SET CustodyRootRemoteId = NULL, CustodyState = N'pending', CustodyConfirmedAtUtc = NULL WHERE Id = '{caseId:D}'");
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, AutomationMcpTestSupport.AllScopes);
        var version = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        var (_, firstId) = await AddWithoutLeaseAsync(
            client, token, caseId, version, "rear.png", "image/png", GreyPixelPng(), "Image", "mcp:original-photo");
        using var replacement = await AutomationMcpTestSupport.PostMcpAsync(
            client, token, AutomationMcpTestSupport.ToolCallPayload(2, "pegasus_document_add", new
            {
                caseId,
                fileName = "note.txt",
                mediaType = "text/plain",
                semanticRole = "Other",
                contentBase64 = Convert.ToBase64String("replacement"u8),
                sourceOccurrenceIdentity = "automation:mcp:original-photo",
                expectedCaseVersion = version + 1,
                operationKey = "mcp:replace-photo"
            }));
        var added = await AutomationMcpTestSupport.ReadStructuredContentAsync(replacement);
        Assert.Equal(2, added.GetProperty("version").GetInt32());
        Assert.Equal("Pending", added.GetProperty("custodyState").GetString());

        // Only the old version has passed the grace period.
        await database.ExecuteAsync($"""
            UPDATE Cases SET CustodyRootRemoteId = N'case-root', CustodyState = N'confirmed',
                CustodyConfirmedAtUtc = SYSUTCDATETIME() WHERE Id = '{caseId:D}';
            UPDATE DocumentVersions SET CreatedAtUtc = DATEADD(hour, -1, CreatedAtUtc) WHERE Id = '{firstId:D}';
            """);
        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var result = await CreateReconciler(scope.ServiceProvider, new MutableClock(DateTimeOffset.UtcNow))
            .ExecuteAsync(1, CancellationToken.None);
        Assert.Equal(1, result.Confirmed);
        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT CustodyStatus FROM DocumentVersions WHERE Id = '{firstId:D}' AND IsCurrent = 0"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT CAST(ImagesComplete AS int) FROM Cases WHERE Id = '{caseId:D}'"));
        Assert.Equal(version + 2, await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId));
    }

    [Fact]
    public async Task AddBeforeInitialCustodyShiftsOrdinalAndReconciles()
    {
        using var box = new PendingCaseBoxHandler();
        var boxClient = CreateBoxClient(box);
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDocumentContentStore>();
                services.AddSingleton<IDocumentContentStore>(_ => new BoxDocumentContentStore(boxClient));
            }));
        using var intakeClient = IntakeWebDriver.CreateClient(factory);
        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, intakeClient, "AB12 CDE", "SHIFT-01");

        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var caseVersion = await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId);
        var noteBytes = "added before initial custody"u8.ToArray();
        const string operationKey = "mcp:early-add-before-custody";
        var addArguments = new
        {
            caseId,
            fileName = "early-note.txt",
            mediaType = "text/plain",
            semanticRole = "Other",
            expectedCaseVersion = caseVersion,
            operationKey,
            contentBase64 = Convert.ToBase64String(noteBytes)
        };

        Guid documentId;
        Guid versionId;
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(71, "pegasus_document_add", addArguments)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var added = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.Equal("Pending", added.GetProperty("custodyState").GetString());
            documentId = added.GetProperty("documentId").GetGuid();
            versionId = added.GetProperty("versionId").GetGuid();
        }

        var database = await factory.DatabaseAsync;
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT Ordinal FROM CaseDocuments WHERE Id = '{documentId:D}'"));

        // Initial custody claims ordinals 1 (.eml) and 2 (instruction.pdf),
        // shifting the unfiled document from ordinal 2 to ordinal 3.
        await ImageIntakeTestData.ProcessCustodyAsync(factory, ExternalWorkKinds.CreateCaseCustody);

        Assert.Equal(3, await database.ScalarAsync<int>(
            $"SELECT Ordinal FROM CaseDocuments WHERE Id = '{documentId:D}'"));

        var sweepClock = new MutableClock(
            DateTimeOffset.UtcNow + PendingCustodyRetryPolicy.InlineFilingGrace + TimeSpan.FromMinutes(1));
        await using (var reconcileScope = mcpFactory.Services.CreateAsyncScope())
        {
            var reconciled = await CreateReconciler(reconcileScope.ServiceProvider, sweepClock)
                .ExecuteAsync(10, CancellationToken.None);
            Assert.Equal(1, reconciled.Confirmed);
            Assert.Equal(0, reconciled.Failures);
        }

        Assert.Equal("Confirmed", await database.ScalarAsync<string>(
            $"SELECT CustodyStatus FROM DocumentVersions WHERE Id = '{versionId:D}'"));
        Assert.Contains("003 early-note.txt", box.FileNames);
    }

    [Fact]
    public async Task AddCanCopyAnIntakeAssetAndTheAuthenticatedDownloadIsByteIdentical()
    {
        using var artifactRoot = new TemporaryArtifactDirectory();
        using var artifactStore = new FileSystemIntakeArtifactStore(artifactRoot.Root);
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true,
            TimeProvider.System,
            artifactStore: artifactStore);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var original = "bytes retained by intake"u8.ToArray();
        using var intakeClient = IntakeWebDriver.CreateClient(factory);
        var upload = await IntakeWebDriver.UploadAndProcessAsync(
            factory,
            intakeClient,
            "source.bin",
            "application/octet-stream",
            original);
        var receiptId = IntakeWebDriver.ReceiptId(upload);
        IntakeAssetRecord asset;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var receipt = await scope.ServiceProvider.GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None);
            asset = Assert.Single(receipt!.AssetRecords, item => item.FileName == "source.bin");
        }

        // The lease is held across the three adds, as in the base64 replay test: a replay sent
        // without one claims a lease for its command at the version the first add has moved on from.
        var (caseVersion, leaseToken) = await AutomationMcpTestSupport.BeginEditAsync(
            client,
            token,
            caseId,
            expectedVersion: 0,
            rpcId: 100);

        using var added = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                101,
                "pegasus_document_add",
                new
                {
                    caseId,
                    fileName = "copied.bin",
                    mediaType = "application/octet-stream",
                    semanticRole = "Other",
                    expectedCaseVersion = caseVersion,
                    editLeaseToken = leaseToken,
                    operationKey = "mcp:copy-intake-asset",
                    intakeReceiptId = receiptId,
                    intakeAssetId = asset.Id
                }));
        var addedResult = await AutomationMcpTestSupport.ReadStructuredContentAsync(added);
        Assert.False(addedResult.GetProperty("isReplay").GetBoolean());
        Assert.Equal(original.Length, addedResult.GetProperty("contentLength").GetInt64());
        Assert.Equal(asset.ContentHash, addedResult.GetProperty("sha256").GetString(), ignoreCase: true);

        using (var replay = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                106,
                "pegasus_document_add",
                new
                {
                    caseId,
                    fileName = "copied.bin",
                    mediaType = "application/octet-stream",
                    semanticRole = "Other",
                    expectedCaseVersion = caseVersion,
                    editLeaseToken = leaseToken,
                    operationKey = "mcp:copy-intake-asset",
                    intakeReceiptId = receiptId,
                    intakeAssetId = asset.Id
                })))
        {
            var replayResult = await AutomationMcpTestSupport.ReadStructuredContentAsync(replay);
            Assert.True(replayResult.GetProperty("isReplay").GetBoolean());
            Assert.Equal(addedResult.GetProperty("occurrenceId").GetGuid(), replayResult.GetProperty("occurrenceId").GetGuid());
            Assert.Equal(addedResult.GetProperty("versionId").GetGuid(), replayResult.GetProperty("versionId").GetGuid());
        }

        using var downloaded = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                102,
                "pegasus_document_download",
                new
                {
                    caseId,
                    occurrenceId = addedResult.GetProperty("occurrenceId").GetGuid(),
                    versionId = addedResult.GetProperty("versionId").GetGuid()
                }));
        var downloadedResult = await AutomationMcpTestSupport.ReadStructuredContentAsync(downloaded);
        var contentUrl = downloadedResult.GetProperty("contentUrl").GetString();
        Assert.False(string.IsNullOrWhiteSpace(contentUrl));
        using var originalRequest = new HttpRequestMessage(HttpMethod.Get, contentUrl);
        originalRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var originalDownload = await client.SendAsync(originalRequest);

        Assert.Equal(HttpStatusCode.OK, originalDownload.StatusCode);
        Assert.Equal(original, await originalDownload.Content.ReadAsByteArrayAsync());

        var rowCountBeforeTamperedCopy = await CaseDocumentRowsAsync(factory, caseId);
        var storedAssetPath = Path.Combine(
            artifactRoot.Root,
            asset.StorageKey.Replace('/', Path.DirectorySeparatorChar));
        await File.WriteAllBytesAsync(storedAssetPath, "tampered retained source"u8.ToArray());
        using var tampered = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                107,
                "pegasus_document_add",
                new
                {
                    caseId,
                    fileName = "tampered-copy.bin",
                    mediaType = "application/octet-stream",
                    semanticRole = "Other",
                    expectedCaseVersion = caseVersion,
                    editLeaseToken = leaseToken,
                    operationKey = "mcp:copy-tampered-intake-asset",
                    intakeReceiptId = receiptId,
                    intakeAssetId = asset.Id
                }));
        Assert.Contains(
            "The retained intake artifact failed integrity validation.",
            await AutomationMcpTestSupport.ReadErrorTextAsync(tampered),
            StringComparison.Ordinal);
        Assert.Equal(rowCountBeforeTamperedCopy, await CaseDocumentRowsAsync(factory, caseId));
    }

    /// <summary>
    /// What Claude Desktop asked for: a photograph arrives as an image block
    /// it can show, re-encoded to the byte budget, and a PDF arrives as its
    /// page text or page picture; the originals stay in custody at the content URL. The adds
    /// present no lease token, so each holds the lease for its one command and
    /// leaves the Case free afterwards.
    /// </summary>
    [Fact]
    public async Task ImageDownloadsAsAnImageBlockAndPdfTextAndScanPagesAreDeliveredAsExpected()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var photograph = NoisyJpeg(1600, 1200);
        Assert.True(photograph.Length > AutomationFileContent.DefaultInlineBytes, "The fixture must exceed the budget.");
        var pdf = IntakeTestEvidence.CreatePdf(
            "Estimate total 1234.56 pounds for the nearside door after the repair procedure and replacement items have been checked.");

        var (imageOccurrence, imageVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 0, "photo.jpg", "image/jpeg", photograph, "Image", "mcp:add-photo");
        var (pdfOccurrence, pdfVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 1, "estimate.pdf", "application/pdf", pdf, "Other", "mcp:add-pdf");

        // The implicit lease is held for the command only: nothing is left on the Case.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseHolderKind IS NULL"));
        Assert.Equal(2, await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, caseId));

        using (var download = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                3,
                "pegasus_document_download",
                new { caseId, occurrenceId = imageOccurrence, versionId = imageVersion })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(download);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal(photograph.Length, structured.GetProperty("contentLength").GetInt64());
            var image = Assert.Single(
                blocks.EnumerateArray(),
                block => block.GetProperty("type").GetString() == "image");
            Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
            var bytes = Convert.FromBase64String(image.GetProperty("data").GetString()!);
            Assert.True(bytes.Length <= AutomationFileContent.DefaultInlineBytes, $"{bytes.Length} bytes exceed the budget.");
            Assert.Equal(0xFF, bytes[0]);
            Assert.Equal(0xD8, bytes[1]);
            using var decoded = SKBitmap.Decode(bytes);
            Assert.NotNull(decoded);
            Assert.True(decoded.Width <= AutomationFileContent.LongestEdge);
            Assert.Contains(
                blocks.EnumerateArray(),
                block => block.GetProperty("type").GetString() == "text"
                    && block.GetProperty("text").GetString()!.Contains("Shown at", StringComparison.Ordinal));
        }

        using (var download = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                4,
                "pegasus_document_download",
                new { caseId, occurrenceId = pdfOccurrence, versionId = pdfVersion })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(download);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.All(blocks.EnumerateArray(), block => Assert.Equal("text", block.GetProperty("type").GetString()));
            Assert.Contains(
                blocks.EnumerateArray(),
                block => block.GetProperty("text").GetString()!.StartsWith("Page 1 of 1", StringComparison.Ordinal)
                    && block.GetProperty("text").GetString()!.Contains("Estimate total 1234.56", StringComparison.Ordinal));
        }

        byte[] rearPhotograph = [.. photograph, 1];
        var (secondImageOccurrence, secondImageVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 2, "photo-rear.jpg", "image/jpeg", rearPhotograph, "Image", "mcp:add-photo-rear");
        var (noteOccurrence, noteVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 3, "note.txt", "text/plain", "batch note text"u8.ToArray(), "Other", "mcp:add-note");

        // At the default limit the walk binds. The first photograph is
        // offered everything after its caption, less base64's growth, so it is
        // the renderer's answer for that bound, not a share; the PDF and then
        // photo-rear.jpg are offered what it leaves, and note.txt what remains
        // after them. The content blocks keep the request order: caption and
        // image, PDF header and page, caption and image, summary and text.
        var renderer = mcpFactory.Services.GetRequiredService<IRenderImageForDelivery>();
        using (var batchDownload = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                5,
                "pegasus_document_download_batch",
                new
                {
                    caseId,
                    documents = new[]
                    {
                        new { occurrenceId = imageOccurrence, versionId = imageVersion },
                        new { occurrenceId = pdfOccurrence, versionId = pdfVersion },
                        new { occurrenceId = secondImageOccurrence, versionId = secondImageVersion },
                        new { occurrenceId = noteOccurrence, versionId = noteVersion }
                    }
                })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(batchDownload);
            Assert.Equal(caseId, structured.GetProperty("caseId").GetGuid());
            var docs = structured.GetProperty("documents").EnumerateArray().ToArray();
            string[] requestOrder = ["photo.jpg", "estimate.pdf", "photo-rear.jpg", "note.txt"];
            Assert.Equal(requestOrder, docs.Select(item => item.GetProperty("fileName").GetString()!).ToArray());
            Assert.Equal(
                [true, true, true, true],
                docs.Select(item => item.GetProperty("contentIncluded").GetBoolean()).ToArray());

            var content = blocks.EnumerateArray().ToArray();
            Assert.Equal(
                ["text", "image", "text", "text", "text", "image", "text", "text"],
                content.Select(block => block.GetProperty("type").GetString()!).ToArray());
            Assert.Equal(
                requestOrder,
                content
                    .Where(block => block.GetProperty("type").GetString() == "text")
                    .Select(block => block.GetProperty("text").GetString()!)
                    .Select(text => requestOrder.FirstOrDefault(
                        name => text.StartsWith($"{name} (", StringComparison.Ordinal)))
                    .OfType<string>()
                    .ToArray());
            Assert.Contains("Estimate total 1234.56", content[3].GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.Equal("batch note text", content[7].GetProperty("text").GetString());

            var first = await renderer.RenderAsync(
                photograph,
                AutomationFileContent.LongestEdge,
                ImageBound(AutomationFileContent.DefaultInlineBytes, content[0]),
                CancellationToken.None);
            Assert.Equal(first.Image!.Content, ImageBytes(content[1]));
            var rear = await renderer.RenderAsync(
                rearPhotograph,
                AutomationFileContent.LongestEdge,
                ImageBound(AutomationFileContent.DefaultInlineBytes - InlineContentBytes(content[..4]), content[4]),
                CancellationToken.None);
            Assert.Equal(rear.Image!.Content, ImageBytes(content[5]));
            var inlineBytes = InlineContentBytes(content);
            Assert.True(
                inlineBytes <= AutomationFileContent.DefaultInlineBytes,
                $"Batch content was {inlineBytes} bytes at its encoded size, above the default {AutomationFileContent.DefaultInlineBytes}.");
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind = N'pegasus_document_download_batch'
              AND Outcome = N'Succeeded'
              AND ActorSubjectId = N'pegasus-automation'
            """));

        var lowTextScan = IntakeTestEvidence.CreatePdf("Estimate total 1234.56 pounds for the nearside door.");
        var (scanOccurrence, scanVersion) = await AddWithoutLeaseAsync(
            client,
            token,
            caseId,
            4,
            "low-text-scan.pdf",
            "application/pdf",
            lowTextScan,
            "Other",
            "mcp:add-low-text-scan");
        using var scanDownload = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                6,
                "pegasus_document_download",
                new { caseId, occurrenceId = scanOccurrence, versionId = scanVersion, maxInlineBytes = 1_000_000 }));
        var (scanBlocks, scanStructured) = await AutomationMcpTestSupport.ReadToolResultAsync(scanDownload);
        Assert.True(scanStructured.GetProperty("contentIncluded").GetBoolean());
        Assert.Contains(scanBlocks.EnumerateArray(), block =>
            block.GetProperty("type").GetString() == "text"
                && block.GetProperty("text").GetString()!.Contains("Page 1 of 1", StringComparison.Ordinal)
                && block.GetProperty("text").GetString()!.Contains("Estimate total 1234.56", StringComparison.Ordinal));
        var scanImage = Assert.Single(
            scanBlocks.EnumerateArray(),
            block => block.GetProperty("type").GetString() == "image");
        Assert.Equal("image/jpeg", scanImage.GetProperty("mimeType").GetString());
        using var decodedScan = SKBitmap.Decode(ImageBytes(scanImage));
        Assert.NotNull(decodedScan);
        Assert.True(
            Math.Max(decodedScan.Width, decodedScan.Height) > 1_000,
            $"The delivered scan's longest edge was {Math.Max(decodedScan.Width, decodedScan.Height)} px.");
    }

    /// <summary>
    /// A PDF whose page text is fewer characters than <c>maxInlineBytes</c> can
    /// still be more UTF-8 bytes, once pound signs and accents are counted.
    /// The batch charges the UTF-8 bytes: at a limit of the text's
    /// characters the PDF does not fit whole, so it is withheld and the
    /// photograph after it is not delivered; at a limit of its UTF-8 bytes the
    /// multi-byte text comes back whole, within that limit.
    /// </summary>
    [Fact]
    public async Task BatchDownloadChargesNonAsciiPdfTextInUtf8Bytes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var pageText = string.Concat(Enumerable.Repeat("£50 café résumé. ", 40));
        var pdf = IntakeTestEvidence.CreatePdf(pageText);
        var photograph = NoisyJpeg(900, 700);

        var (pdfOccurrence, pdfVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 0, "estimate.pdf", "application/pdf", pdf, "Other", "mcp:add-nonascii-pdf");
        var (imageOccurrence, imageVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 1, "photo.jpg", "image/jpeg", photograph, "Image", "mcp:add-nonascii-photo");

        int characters;
        int utf8Bytes;
        using (var single = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                6,
                "pegasus_document_download",
                new { caseId, occurrenceId = pdfOccurrence, versionId = pdfVersion })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(single);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            var text = string.Concat(blocks.EnumerateArray()
                .Where(block => block.GetProperty("type").GetString() == "text")
                .Select(block => block.GetProperty("text").GetString()));
            // Helvetica extraction keeps the pound sign. The café/résumé accents
            // are in the PDF; the budget proof is the multi-byte text that comes back.
            Assert.Contains("£", text, StringComparison.Ordinal);
            characters = text.Length;
            utf8Bytes = Encoding.UTF8.GetByteCount(text);
            Assert.True(
                utf8Bytes > characters,
                $"The fixture must be more UTF-8 bytes ({utf8Bytes}) than characters ({characters}).");
        }

        // Its characters would fit; its UTF-8 bytes do not, so it is withheld
        // whole and the walk stops before the photograph.
        var (atCharacters, _) = await BatchAsync(characters);
        var withheld = atCharacters.GetProperty("documents").EnumerateArray().ToArray();
        Assert.Equal(
            ["estimate.pdf", "photo.jpg"],
            withheld.Select(item => item.GetProperty("fileName").GetString()!).ToArray());
        Assert.All(withheld, item => Assert.False(item.GetProperty("contentIncluded").GetBoolean()));
        Assert.Equal(AutomationFileContent.DoesNotFitWholeNotice(characters), withheld[0].GetProperty("notice").GetString());
        Assert.Equal(AutomationFileContent.AfterTheStopNotice, withheld[1].GetProperty("notice").GetString());

        // At its UTF-8 bytes it comes back whole and fills the limit exactly;
        // nothing remains for the photograph.
        var (atBytes, blocksAtBytes) = await BatchAsync(utf8Bytes);
        var delivered = atBytes.GetProperty("documents").EnumerateArray().ToArray();
        Assert.True(delivered[0].GetProperty("contentIncluded").GetBoolean());
        Assert.False(delivered[1].GetProperty("contentIncluded").GetBoolean());
        Assert.Equal(AutomationFileContent.DoesNotFitWholeNotice(utf8Bytes), delivered[1].GetProperty("notice").GetString());
        var pdfBlocks = blocksAtBytes.EnumerateArray().SkipLast(1).ToArray();
        Assert.Contains(pdfBlocks, block => block.GetProperty("text").GetString()!.Contains('£', StringComparison.Ordinal));
        Assert.Equal(utf8Bytes, pdfBlocks.Sum(block => Encoding.UTF8.GetByteCount(block.GetProperty("text").GetString()!)));

        async Task<(JsonElement Structured, JsonElement Blocks)> BatchAsync(int maxInlineBytes)
        {
            using var batch = await AutomationMcpTestSupport.PostMcpAsync(
                client,
                token,
                AutomationMcpTestSupport.ToolCallPayload(
                    7,
                    "pegasus_document_download_batch",
                    new
                    {
                        caseId,
                        maxInlineBytes,
                        documents = new[]
                        {
                            new { occurrenceId = pdfOccurrence, versionId = pdfVersion },
                            new { occurrenceId = imageOccurrence, versionId = imageVersion }
                        }
                    }));
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(batch);
            return (structured, blocks);
        }
    }

    [Fact]
    public async Task DocumentTextPdfKeepsWholePagesWithinTheByteLimitAndResumes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(host);
        using var client = host.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, AutomationMcpTestSupport.AllScopes);
        var firstText = "First page " + new string('A', 650);
        var secondText = "Second page " + new string('B', 650);
        var pdf = IntakeTestEvidence.CreateMultiPagePdf(firstText, secondText);
        var (occurrenceId, versionId) = await AddWithoutLeaseAsync(
            client, token, caseId, 0, "budget.pdf", "application/pdf", pdf, "Other", "mcp:budget-pdf");

        using (var first = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(1, "pegasus_document_download",
                new { caseId, occurrenceId, versionId, maxInlineBytes = 1024 })))
        {
            var (blocks, result) = await AutomationMcpTestSupport.ReadToolResultAsync(first);
            Assert.True(result.GetProperty("contentIncluded").GetBoolean());
            var content = blocks.EnumerateArray().ToArray();
            Assert.True(InlineContentBytes(content) <= 1024);
            Assert.Contains(content, block => block.GetProperty("text").GetString()!.Contains("First page", StringComparison.Ordinal));
            Assert.DoesNotContain(content, block => block.GetProperty("text").GetString()!.Contains("Second page", StringComparison.Ordinal));
            Assert.Contains("fromPage=2", result.GetProperty("notice").GetString(), StringComparison.Ordinal);
        }

        using var second = await AutomationMcpTestSupport.PostMcpAsync(client, token,
            AutomationMcpTestSupport.ToolCallPayload(2, "pegasus_document_download",
                new { caseId, occurrenceId, versionId, maxInlineBytes = 1024, fromPage = 2 }));
        var (secondBlocks, secondResult) = await AutomationMcpTestSupport.ReadToolResultAsync(second);
        Assert.True(secondResult.GetProperty("contentIncluded").GetBoolean());
        Assert.True(InlineContentBytes(secondBlocks.EnumerateArray()) <= 1024);
        Assert.Contains(secondBlocks.EnumerateArray(), block =>
            block.GetProperty("text").GetString()!.Contains("Second page", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DocumentPdfDownloadStartsAtFromPageAndRefusesOutOfRangePages()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var pdf = IntakeTestEvidence.CreateMultiPagePdf(
            "First page " + new string('A', 100),
            "Second page " + new string('B', 100),
            "Third page " + new string('C', 100));
        var (occurrenceId, versionId) = await AddWithoutLeaseAsync(
            client,
            token,
            caseId,
            0,
            "pages.pdf",
            "application/pdf",
            pdf,
            "Other",
            "mcp:multi-page-pdf");

        using (var firstPage = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                103,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(firstPage);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Contains(blocks.EnumerateArray(), block =>
                block.GetProperty("text").GetString()!.StartsWith("Page 1 of 3", StringComparison.Ordinal));
        }

        using (var lastPage = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                104,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId, fromPage = 3 })))
        {
            var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(lastPage);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            var pageText = string.Concat(blocks.EnumerateArray()
                .Where(block => block.GetProperty("type").GetString() == "text")
                .Select(block => block.GetProperty("text").GetString()));
            Assert.Contains("Page 3 of 3", pageText, StringComparison.Ordinal);
            Assert.DoesNotContain("Page 1 of 3", pageText, StringComparison.Ordinal);
        }

        using var beyond = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                105,
                "pegasus_document_download",
                new { caseId, occurrenceId, versionId, fromPage = 4 }));
        // The refusal is read as raw JSON, where the apostrophe of "PDF's" is escaped.
        var beyondError = await AutomationMcpTestSupport.ReadErrorTextAsync(beyond);
        Assert.Contains("fromPage 4 exceeds this PDF", beyondError, StringComparison.Ordinal);
        Assert.Contains("3 pages", beyondError, StringComparison.Ordinal);
    }

    /// <summary>
    /// The walk at a limit the photograph cannot fit: the PDF comes back, the
    /// undecodable image is withheld with its reason and does not stop the
    /// walk, the photograph for which no quality fits stops it, and
    /// the text file after it is withheld unread. Every withheld item keeps
    /// its whole line, and only the PDF, the one item handed back, has a
    /// <c>document_downloaded</c> row.
    /// </summary>
    [Fact]
    public async Task BatchDownloadRecordsRowsOnlyForDeliveredItems()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var pdf = IntakeTestEvidence.CreatePdf("Estimate total 1234.56 pounds for the nearside door.");
        var (pdfOccurrence, pdfVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 0, "estimate.pdf", "application/pdf", pdf, "Other", "mcp:rows-pdf");
        var (brokenOccurrence, brokenVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 1, "broken.jpg", "image/jpeg", "not an image at all"u8.ToArray(), "Other", "mcp:rows-broken");
        var (photoOccurrence, photoVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 2, "photo.jpg", "image/jpeg", NoisyJpeg(900, 700), "Image", "mcp:rows-photo");
        var (noteOccurrence, noteVersion) = await AddWithoutLeaseAsync(
            client, token, caseId, 3, "note.txt", "text/plain", "after the stop"u8.ToArray(), "Other", "mcp:rows-note");
        const int inlineLimit = 2000;

        using var batch = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                9,
                "pegasus_document_download_batch",
                new
                {
                    caseId,
                    maxInlineBytes = inlineLimit,
                    documents = new[]
                    {
                        new { occurrenceId = pdfOccurrence, versionId = pdfVersion },
                        new { occurrenceId = brokenOccurrence, versionId = brokenVersion },
                        new { occurrenceId = photoOccurrence, versionId = photoVersion },
                        new { occurrenceId = noteOccurrence, versionId = noteVersion }
                    }
                }));
        var (blocks, structured) = await AutomationMcpTestSupport.ReadToolResultAsync(batch);
        var documents = structured.GetProperty("documents").EnumerateArray().ToArray();
        Assert.Equal(
            ["estimate.pdf", "broken.jpg", "photo.jpg", "note.txt"],
            documents.Select(item => item.GetProperty("fileName").GetString()!).ToArray());
        Assert.Equal(
            [true, false, false, false],
            documents.Select(item => item.GetProperty("contentIncluded").GetBoolean()).ToArray());
        Assert.Equal(AutomationFileContent.UndecodableImageNotice, documents[1].GetProperty("notice").GetString());
        Assert.Equal(AutomationFileContent.DoesNotFitWholeNotice(inlineLimit), documents[2].GetProperty("notice").GetString());
        Assert.Equal(AutomationFileContent.AfterTheStopNotice, documents[3].GetProperty("notice").GetString());

        // The PDF's header and page, then one whole line per withheld item,
        // each ending at its own contentUrl, in request order.
        var content = blocks.EnumerateArray().ToArray();
        Assert.All(content, block => Assert.Equal("text", block.GetProperty("type").GetString()));
        Assert.Equal(5, content.Length);
        Assert.Contains("Estimate total 1234.56", content[1].GetProperty("text").GetString(), StringComparison.Ordinal);
        for (var index = 1; index < documents.Length; index++)
        {
            var line = content[index + 1].GetProperty("text").GetString()!;
            Assert.StartsWith($"{documents[index].GetProperty("fileName").GetString()} (", line, StringComparison.Ordinal);
            Assert.EndsWith($"contentUrl: {documents[index].GetProperty("contentUrl").GetString()}", line, StringComparison.Ordinal);
        }
        Assert.True(InlineContentBytes(content) <= inlineLimit);

        var operationKey = structured.GetProperty("operationKey").GetString();
        Assert.Equal(
            $"{operationKey}:0",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"""
                SELECT STRING_AGG(CorrelationId, N',') FROM ActionHistory
                WHERE EventKind = N'document_downloaded'
                  AND CorrelationId LIKE N'{operationKey}:%'
                """));
    }

    /// <summary>
    /// An image already smaller than the renderer's floor edge is rendered at
    /// its own size, not refused as if no quality fitted, so it cannot stop a
    /// batch it fits. The renderer's floor in bytes is a rendering it
    /// can give: one grey pixel renders at it, and a byte less fits nothing.
    /// </summary>
    [Fact]
    public async Task ASmallImageRendersAtItsOwnSizeAndTheByteFloorIsARendering()
    {
        var renderer = new ImageDeliveryRenderer();

        var small = await renderer.RenderAsync(
            NoisyJpeg(200, 150),
            AutomationFileContent.LongestEdge,
            AutomationFileContent.DefaultInlineBytes,
            CancellationToken.None);
        var image = Assert.IsType<DeliveryImage>(small.Image);
        Assert.Equal((200, 150, false), (image.Width, image.Height, image.Downscaled));

        var pixel = GreyPixelPng();
        var atFloor = await renderer.RenderAsync(
            pixel, AutomationFileContent.LongestEdge, renderer.MinimumBytes, CancellationToken.None);
        Assert.NotNull(atFloor.Image);
        var belowFloor = await renderer.RenderAsync(
            pixel, AutomationFileContent.LongestEdge, renderer.MinimumBytes - 1, CancellationToken.None);
        Assert.Equal(DeliveryImageRefusal.NoQualityFits, belowFloor.Refusal);
    }

    /// <summary>
    /// One item that is not the Case's confirmed current version refuses the
    /// whole batch beside a valid one: nothing is opened and no
    /// <c>document_downloaded</c> row is written (19 October 2026).
    /// </summary>
    [Fact]
    public async Task BatchDownloadFailsClosedWhenOneItemIsUnknownUnconfirmedRemovedOrFromAnotherCase()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDocumentContentStore>();
                services.AddSingleton(provider =>
                    new CountingDocumentContentStore(provider.GetRequiredService<LocalDocumentContentStore>()));
                services.AddSingleton<IDocumentContentStore>(provider =>
                    provider.GetRequiredService<CountingDocumentContentStore>());
            }));
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var valid = await AddWithoutLeaseAsync(
            client, token, caseId, 0, "valid.txt", "text/plain", "valid"u8.ToArray(), "Other", "mcp:closed-valid");
        var unconfirmed = await AddWithoutLeaseAsync(
            client, token, caseId, 1, "pending.txt", "text/plain", "pending"u8.ToArray(), "Other", "mcp:closed-pending");
        var removed = await AddWithoutLeaseAsync(
            client, token, caseId, 2, "removed.txt", "text/plain", "removed"u8.ToArray(), "Other", "mcp:closed-removed");
        var otherCaseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        var foreign = await AddWithoutLeaseAsync(
            client,
            token,
            otherCaseId,
            await AutomationMcpTestSupport.GetWorkflowVersionAsync(mcpFactory, otherCaseId),
            "foreign.txt",
            "text/plain",
            "foreign"u8.ToArray(),
            "Other",
            "mcp:closed-foreign");
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE DocumentVersions SET CustodyStatus = N'Pending' WHERE Id = '{unconfirmed.VersionId:D}'");
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE DocumentVersions SET IsLogicallyRemoved = 1, IsCurrent = 0 WHERE Id = '{removed.VersionId:D}'");
        var store = mcpFactory.Services.GetRequiredService<CountingDocumentContentStore>();
        var opensBefore = store.Opens;

        (Guid OccurrenceId, Guid VersionId)[] refused = [(Guid.NewGuid(), Guid.NewGuid()), unconfirmed, removed, foreign];
        for (var index = 0; index < refused.Length; index++)
        {
            using var response = await AutomationMcpTestSupport.PostMcpAsync(
                client,
                token,
                AutomationMcpTestSupport.ToolCallPayload(
                    20 + index,
                    "pegasus_document_download_batch",
                    new
                    {
                        caseId,
                        documents = new[]
                        {
                            new { occurrenceId = valid.OccurrenceId, versionId = valid.VersionId },
                            new { occurrenceId = refused[index].OccurrenceId, versionId = refused[index].VersionId }
                        }
                    }));
            using var refusal = await AutomationMcpTestSupport.ReadJsonRpcAsync(response);
            Assert.Contains(
                "The document version was not found.",
                refusal.RootElement.ToString(),
                StringComparison.Ordinal);
        }

        Assert.Equal(opensBefore, store.Opens);
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'document_downloaded'"));
    }

    [Fact]
    public async Task DocumentToolsRefuseValidationFailuresWithoutLeakingTheLeaseToken()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.documents");
        var leaked = new string('d', 64);

        using (var badRole = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AddPayload(70, Guid.NewGuid(), "x"u8.ToArray(), "NotARole", 0, leaked, "mcp:document-bad-role")))
        {
            var body = (await AutomationMcpTestSupport.ReadJsonRpcAsync(badRole)).RootElement.ToString();
            Assert.Contains("semantic role", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(leaked, body, StringComparison.Ordinal);
        }

        // No lease token means the tool claims the lease itself; on a case that
        // does not exist the claim is refused and nothing is written.
        using (var unknownCase = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AddPayload(71, Guid.NewGuid(), "x"u8.ToArray(), "Other", 0, "", "mcp:document-unknown-case")))
        {
            var body = await AutomationMcpTestSupport.ReadErrorTextAsync(unknownCase);
            Assert.DoesNotContain("edit lease token is required", body, StringComparison.OrdinalIgnoreCase);
        }

        using (var emptyVersion = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                73,
                "pegasus_document_download",
                new { caseId = Guid.NewGuid(), occurrenceId = Guid.NewGuid(), versionId = Guid.Empty })))
        {
            var body = (await AutomationMcpTestSupport.ReadJsonRpcAsync(emptyVersion)).RootElement.ToString();
            Assert.Contains("version identifier", body, StringComparison.OrdinalIgnoreCase);
        }

        using (var emptyBatch = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                74,
                "pegasus_document_download_batch",
                new { caseId = Guid.NewGuid(), documents = Array.Empty<object>() })))
        {
            var body = (await AutomationMcpTestSupport.ReadJsonRpcAsync(emptyBatch)).RootElement.ToString();
            Assert.Contains("Between 1 and 25 documents are required", body, StringComparison.OrdinalIgnoreCase);
        }

        using (var oversizeBatch = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                75,
                "pegasus_document_download_batch",
                new
                {
                    caseId = Guid.NewGuid(),
                    documents = Enumerable.Range(0, 26)
                        .Select(_ => new { occurrenceId = Guid.NewGuid(), versionId = Guid.NewGuid() })
                        .ToArray()
                })))
        {
            var body = (await AutomationMcpTestSupport.ReadJsonRpcAsync(oversizeBatch)).RootElement.ToString();
            Assert.Contains("Between 1 and 25 documents are required", body, StringComparison.OrdinalIgnoreCase);
        }

        var duplicateOccurrence = Guid.NewGuid();
        var duplicateVersion = Guid.NewGuid();
        using (var duplicateBatch = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                76,
                "pegasus_document_download_batch",
                new
                {
                    caseId = Guid.NewGuid(),
                    documents = new[]
                    {
                        new { occurrenceId = duplicateOccurrence, versionId = duplicateVersion },
                        new { occurrenceId = duplicateOccurrence, versionId = duplicateVersion }
                    }
                })))
        {
            var body = (await AutomationMcpTestSupport.ReadJsonRpcAsync(duplicateBatch)).RootElement.ToString();
            Assert.Contains("Each document version may be named once", body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(6, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE ActorKind = N'Automation'
              AND EventKind IN (N'pegasus_document_add', N'pegasus_document_download', N'pegasus_document_download_batch')
              AND Outcome = N'Failed'
            """));
    }

    [Fact]
    public async Task DocumentToolsEnforceTheDocumentsScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var casesOnlyToken = await AutomationMcpTestSupport.RequestTokenAsync(client, "automation.cases");

        var payloads = new[]
        {
            AddPayload(
                80,
                Guid.NewGuid(),
                "x"u8.ToArray(),
                "Other",
                0,
                new string('e', 64),
                "mcp:document-scope-denied"),
            AutomationMcpTestSupport.ToolCallPayload(
                81,
                "pegasus_document_download",
                new { caseId = Guid.NewGuid(), occurrenceId = Guid.NewGuid(), versionId = Guid.NewGuid() }),
            AutomationMcpTestSupport.ToolCallPayload(
                82,
                "pegasus_document_download_batch",
                new
                {
                    caseId = Guid.NewGuid(),
                    documents = new[] { new { occurrenceId = Guid.NewGuid(), versionId = Guid.NewGuid() } }
                }),
            AutomationMcpTestSupport.ToolCallPayload(
                83,
                "pegasus_upload_begin",
                new { totalBytes = 1, sha256 = new string('a', 64), operationKey = "mcp:upload-scope-denied" }),
            AutomationMcpTestSupport.ToolCallPayload(
                84,
                "pegasus_upload_part",
                new { uploadId = Guid.NewGuid(), partNumber = 1, contentBase64 = "eA==", sha256 = new string('a', 64) })
        };

        // Each tool refuses a token without automation.documents before it runs.
        foreach (var payload in payloads)
        {
            using var response = await AutomationMcpTestSupport.PostMcpAsync(
                client, casesOnlyToken, payload);
            await AutomationMcpTestSupport.AssertScopeDeniedAsync(response, AutomationMcp.DocumentsScope);
        }

        Assert.Equal(payloads.Length, await AutomationMcpTestSupport.CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task IntakeAssetSourceRequiresBothDocumentsAndIntakeScopes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var payload = AutomationMcpTestSupport.ToolCallPayload(
            85,
            "pegasus_document_add",
            new
            {
                caseId = Guid.NewGuid(),
                fileName = "copy.bin",
                mediaType = "application/octet-stream",
                semanticRole = "Other",
                expectedCaseVersion = 0,
                operationKey = "mcp:copy-intake-scope",
                intakeReceiptId = Guid.NewGuid(),
                intakeAssetId = Guid.NewGuid()
            });

        var documentsOnly = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcp.DocumentsScope);
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(client, documentsOnly, payload))
        {
            await AutomationMcpTestSupport.AssertScopeDeniedAsync(response, AutomationMcp.IntakeScope);
        }

        var intakeOnly = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcp.IntakeScope);
        using (var response = await AutomationMcpTestSupport.PostMcpAsync(client, intakeOnly, payload))
        {
            await AutomationMcpTestSupport.AssertScopeDeniedAsync(response, AutomationMcp.DocumentsScope);
        }
    }

    [Fact]
    public async Task IntakeAssetSourceRequiresTheReceiptAndAssetAsItsOnlyContentSource()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var common = new Dictionary<string, object>
        {
            ["caseId"] = Guid.NewGuid(),
            ["fileName"] = "copy.bin",
            ["mediaType"] = "application/octet-stream",
            ["semanticRole"] = "Other",
            ["expectedCaseVersion"] = 0,
            ["operationKey"] = "mcp:copy-intake-invalid-source"
        };
        object[] invalidSources =
        [
            common,
            new Dictionary<string, object>(common) { ["intakeReceiptId"] = Guid.NewGuid() },
            new Dictionary<string, object>(common) { ["intakeAssetId"] = Guid.NewGuid() },
            new Dictionary<string, object>(common)
            {
                ["intakeReceiptId"] = Guid.NewGuid(),
                ["intakeAssetId"] = Guid.NewGuid(),
                ["contentBase64"] = "eA=="
            },
            new Dictionary<string, object>(common)
            {
                ["intakeReceiptId"] = Guid.NewGuid(),
                ["intakeAssetId"] = Guid.NewGuid(),
                ["uploadId"] = Guid.NewGuid()
            }
        ];

        foreach (var arguments in invalidSources)
        {
            using var response = await AutomationMcpTestSupport.PostMcpAsync(
                client,
                token,
                AutomationMcpTestSupport.ToolCallPayload(86, "pegasus_document_add", arguments));

            Assert.Contains(
                "Exactly one of contentBase64, uploadId, or intakeReceiptId and intakeAssetId",
                await AutomationMcpTestSupport.ReadErrorTextAsync(response),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnUnknownIntakeAssetPairIsRefusedWithoutCreatingADocument()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        using var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                87,
                "pegasus_document_add",
                new
                {
                    caseId,
                    fileName = "copy.bin",
                    mediaType = "application/octet-stream",
                    semanticRole = "Other",
                    expectedCaseVersion = 0,
                    operationKey = "mcp:copy-intake-missing",
                    intakeReceiptId = Guid.NewGuid(),
                    intakeAssetId = Guid.NewGuid()
                }));

        Assert.Contains(
            "The intake asset was not found",
            await AutomationMcpTestSupport.ReadErrorTextAsync(response),
            StringComparison.Ordinal);
        Assert.Equal(0, await CaseDocumentRowsAsync(factory, caseId));
    }

    /// <summary>
    /// Adding an extracted video frame or photograph through <c>pegasus_document_add</c>
    /// as <c>Image</c> enforces JPEG or PNG bytes, marks the Case's images complete,
    /// and moves an eligible Not ready Case with mileage to Review.
    /// </summary>
    [Fact]
    public async Task AddingAnImageCompletesCaseImagesAndRefusesNonImageMediaTypes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(
            mcpFactory,
            new(InstructionComplete: true, ImagesComplete: false));
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(
            client,
            AutomationMcpTestSupport.AllScopes);
        var (version, leaseToken) = await AutomationMcpTestSupport.BeginEditAsync(
            client, token, caseId, expectedVersion: 0, rpcId: 91);

        using (var details = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(92, "pegasus_case_update_details", new
            {
                caseId,
                expectedVersion = version,
                editLeaseToken = leaseToken,
                operationKey = "mcp:image-readiness-mileage",
                reason = "Recorded vehicle mileage before filing video frame.",
                vehicleRegistration = "AB12CDE",
                vehicleMileage = 44_200,
                vehicleMileageUnit = "miles"
            })))
        {
            version = (await AutomationMcpTestSupport.ReadStructuredContentAsync(details))
                .GetProperty("caseVersion")
                .GetInt64();
        }

        // Mileage and instruction are present, so only Images keeps the Case Not ready.
        Assert.Equal(
            "NotReady",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));

        using (var refused = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(93, "pegasus_document_add", new
            {
                caseId,
                fileName = "frame.txt",
                mediaType = "text/plain",
                contentBase64 = Convert.ToBase64String("not-a-photograph"u8.ToArray()),
                semanticRole = "Image",
                expectedCaseVersion = version,
                editLeaseToken = leaseToken,
                operationKey = "mcp:image-readiness-refused"
            })))
        {
            var error = await AutomationMcpTestSupport.ReadErrorTextAsync(refused);
            Assert.Contains("JPEG or PNG", error, StringComparison.OrdinalIgnoreCase);
        }

        using (var added = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(94, "pegasus_document_add", new
            {
                caseId,
                fileName = "walkaround-frame-00m14s.png",
                mediaType = "image/png",
                contentBase64 = Convert.ToBase64String(GreyPixelPng()),
                semanticRole = "Image",
                expectedCaseVersion = version,
                editLeaseToken = leaseToken,
                operationKey = "mcp:image-readiness-added"
            })))
        {
            _ = await AutomationMcpTestSupport.ReadStructuredContentAsync(added);
        }

        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM Cases WHERE Id = '{caseId:D}' AND ImagesComplete = 1"));
        Assert.Equal(
            "Review",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task DuplicateImageReturnsTheOmittedNameAndOneHistoryLineEvenOnReplay()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = AutomationMcpTestSupport.WithAutomationMcp(factory);
        var caseId = await AutomationMcpTestSupport.SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await AutomationMcpTestSupport.RequestTokenAsync(client, AutomationMcpTestSupport.AllScopes);
        var picture = GreyPixelPng();
        await AddWithoutLeaseAsync(client, token, caseId, 0, "first.png", "image/png", picture, "Image", "mcp:first");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await AutomationMcpTestSupport.PostMcpAsync(client, token,
                AutomationMcpTestSupport.ToolCallPayload(101 + attempt, "pegasus_document_add", new
                {
                    caseId, fileName = "again.png", mediaType = "image/png", semanticRole = "Image",
                    contentBase64 = Convert.ToBase64String(picture), expectedCaseVersion = 1, operationKey = "mcp:again"
                }));
            var result = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
            Assert.Equal("again.png", Assert.Single(result.GetProperty("filesAlreadyHeld").EnumerateArray()).GetString());
            Assert.Equal("AlreadyHeld", result.GetProperty("custodyState").GetString());
            Assert.Equal(attempt > 0, result.GetProperty("isReplay").GetBoolean());
        }
        await using var db = await (await factory.DatabaseAsync).CreateContextAsync();
        Assert.Single(await db.Set<DocumentOccurrenceEntity>().Where(item => item.CaseId == caseId).ToListAsync());
        Assert.Single(await db.CaseWorkflowEvents.Where(item =>
            item.CaseId == caseId && item.EventType == CaseImageFiling.DuplicateEvent).ToListAsync());
    }

    private static async Task<(Guid OccurrenceId, Guid VersionId)> AddWithoutLeaseAsync(
        HttpClient client,
        string token,
        Guid caseId,
        long expectedCaseVersion,
        string fileName,
        string mediaType,
        byte[] content,
        string semanticRole,
        string operationKey)
    {
        using var response = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                1,
                "pegasus_document_add",
                new
                {
                    caseId,
                    fileName,
                    mediaType,
                    contentBase64 = Convert.ToBase64String(content),
                    semanticRole,
                    expectedCaseVersion,
                    operationKey
                }));
        var structured = await AutomationMcpTestSupport.ReadStructuredContentAsync(response);
        return (structured.GetProperty("occurrenceId").GetGuid(), structured.GetProperty("versionId").GetGuid());
    }

    private static Task<int> CaseDocumentRowsAsync(IntakeWebApplicationFactory factory, Guid caseId) =>
        factory.Database.ScalarAsync<int>(
            $"""
            SELECT (SELECT COUNT(*) FROM CaseDocuments WHERE CaseId = '{caseId:D}')
                 + (SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}')
                 + (SELECT COUNT(*) FROM DocumentVersions v JOIN CaseDocuments d ON d.Id = v.DocumentId
                    WHERE d.CaseId = '{caseId:D}')
            """);

    /// <summary>
    /// What the content array costs at its encoded size, as the batch charges
    /// it: text at its UTF-8 bytes, an image block at its base64 length.
    /// </summary>
    private static int InlineContentBytes(IEnumerable<JsonElement> blocks)
    {
        var total = 0;
        foreach (var block in blocks)
        {
            switch (block.GetProperty("type").GetString())
            {
                case "text":
                    total += Encoding.UTF8.GetByteCount(block.GetProperty("text").GetString() ?? string.Empty);
                    break;
                case "image":
                    total += block.GetProperty("data").GetString()!.Length;
                    break;
            }
        }

        return total;
    }

    /// <summary>
    /// The bound the batch offers an image: what remains after its
    /// summary and the longest caption tail an image can carry, less
    /// base64's four bytes for three. The summary is the caption up to its tail.
    /// </summary>
    private static int ImageBound(int remaining, JsonElement caption)
    {
        var text = caption.GetProperty("text").GetString()!;
        var summary = text[..text.IndexOf(" Shown at ", StringComparison.Ordinal)];
        const string LongestTail = " Shown at 1568x1568; the original is unchanged at contentUrl.";
        return (remaining - Encoding.UTF8.GetByteCount(summary) - Encoding.UTF8.GetByteCount(LongestTail)) / 4 * 3;
    }

    private static byte[] ImageBytes(JsonElement image) =>
        Convert.FromBase64String(image.GetProperty("data").GetString()!);

    private sealed class TemporaryArtifactDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(
            Path.GetTempPath(),
            "Pegasus.IntegrationTests",
            Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>The local content store, counting every content open.</summary>
    private sealed class CountingDocumentContentStore(IDocumentContentStore inner) : IDocumentContentStore
    {
        private int opens;

        public int Opens => Volatile.Read(ref opens);

        public bool RequiresCaseRootFolder => inner.RequiresCaseRootFolder;

        public Task StoreAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            inner.StoreAsync(caseId, caseReference, versionId, content, expectedSha256, cancellationToken);

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            ReadOnlyMemory<byte> content,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            inner.StoreVersionAsync(address, content, expectedSha256, cancellationToken);

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            inner.StoreVersionAsync(address, content, contentLength, expectedSha256, cancellationToken);

        public Task<Stream> OpenReadAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref opens);
            return inner.OpenReadAsync(caseId, caseReference, versionId, expectedSha256, expectedLength, cancellationToken);
        }

        public Task<Stream> OpenReadVersionAsync(
            ManagedDocumentContentAddress address,
            string expectedSha256,
            long expectedLength,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref opens);
            return inner.OpenReadVersionAsync(address, expectedSha256, expectedLength, cancellationToken);
        }

        public Task DeleteAsync(
            Guid caseId,
            string caseReference,
            Guid versionId,
            CancellationToken cancellationToken) =>
            inner.DeleteAsync(caseId, caseReference, versionId, cancellationToken);
    }

    /// <summary>A photograph-sized JPEG that does not compress: random pixels.</summary>
    private static byte[] NoisyJpeg(int width, int height)
    {
        var random = new Random(20261001);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        random.NextBytes(pixels);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 92);
        return encoded.ToArray();
    }

    /// <summary>One mid-grey pixel, losslessly, so it reaches the renderer unchanged.</summary>
    private static byte[] GreyPixelPng()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(new SKColor(128, 128, 128));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static async Task<Guid> StageSinglePartUploadAsync(
        HttpClient client,
        string token,
        byte[] content,
        string sha256,
        string operationKey)
    {
        Guid uploadId;
        using (var begin = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                51,
                "pegasus_upload_begin",
                new { totalBytes = (long)content.Length, sha256, operationKey })))
        {
            Assert.Equal(HttpStatusCode.OK, begin.StatusCode);
            uploadId = (await AutomationMcpTestSupport.ReadStructuredContentAsync(begin))
                .GetProperty("uploadId").GetGuid();
        }

        using (var part = await AutomationMcpTestSupport.PostMcpAsync(
            client,
            token,
            AutomationMcpTestSupport.ToolCallPayload(
                52,
                "pegasus_upload_part",
                new
                {
                    uploadId,
                    partNumber = 1,
                    contentBase64 = Convert.ToBase64String(content),
                    sha256
                })))
        {
            Assert.Equal(HttpStatusCode.OK, part.StatusCode);
            _ = await AutomationMcpTestSupport.ReadStructuredContentAsync(part);
        }

        return uploadId;
    }

    private static ReconcilePendingArtifactCustody CreateReconciler(
        IServiceProvider services,
        MutableClock clock) =>
        new(
            services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            services.GetRequiredService<IDocumentContentStore>(),
            services.GetRequiredService<IIntakeArtifactStore>(),
            clock);

    private static BoxContentClient CreateBoxClient(PendingCaseBoxHandler handler) =>
        new(
            new(
                new Uri("https://api.box.com/2.0/"),
                new Uri("https://upload.box.com/api/2.0/"),
                PendingCaseBoxHandler.RootId,
                "test", "test", "test", "test", "test", "test", "holding-folder"),
            new HttpClient(handler, disposeHandler: false),
            new StaticBoxAuthorizationHeaderProvider(),
            TimeProvider.System,
            new MemoryCache(new MemoryCacheOptions()));

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private sealed class StaticBoxAuthorizationHeaderProvider : IBoxAuthorizationHeaderProvider
    {
        public Task<string> GetAuthorizationHeaderAsync(CancellationToken cancellationToken) =>
            Task.FromResult("Bearer test-token");

        public Task<bool> RenewIfDueAsync(CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class MismatchedStagingStore(FileSystemIntakeArtifactStore inner) : IIntakeQuarantineArtifactStore
    {
        public bool FailNext { get; set; }

        public async Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content, long contentLength, CancellationToken cancellationToken)
        {
            var stored = await inner.StoreStreamAsync(content, contentLength, cancellationToken);
            if (!FailNext)
            {
                return stored;
            }

            FailNext = false;
            return stored with { ContentHash = new string('0', 64) };
        }

        public Task VerifyAsync(IntakeQuarantineArtifact artifact, CancellationToken cancellationToken) =>
            inner.VerifyAsync(artifact, cancellationToken);
    }

    private sealed class PendingCaseBoxHandler : HttpMessageHandler
    {
        public const string RootId = "405543781910";
        private readonly Lock gate = new();
        private readonly List<BoxFile> files = [];

        public int FileCount
        {
            get
            {
                lock (gate)
                {
                    return files.Count;
                }
            }
        }

        public string[] FileNames
        {
            get
            {
                lock (gate)
                {
                    return [.. files.Select(file => file.Name)];
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path == "/api/2.0/files/content")
            {
                var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
                using var attributes = JsonDocument.Parse(
                    await Part(multipart, "attributes").ReadAsStringAsync(cancellationToken));
                var parentId = attributes.RootElement.GetProperty("parent").GetProperty("id").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(parentId));
                var name = attributes.RootElement.GetProperty("name").GetString()!;
                var content = await Part(multipart, "file").ReadAsByteArrayAsync(cancellationToken);
                lock (gate)
                {
                    var created = new BoxFile($"file-{files.Count + 1}", name, content, parentId);
                    files.Add(created);
                    return Json(new { entries = new[] { FileJson(created) } });
                }
            }

            if (request.Method == HttpMethod.Get
                && path.StartsWith("/2.0/folders/", StringComparison.Ordinal)
                && !path.EndsWith("/items", StringComparison.Ordinal))
            {
                var folderId = Uri.UnescapeDataString(path["/2.0/folders/".Length..]);
                return Json(new
                {
                    id = folderId,
                    name = "case-folder",
                    type = "folder",
                    parent = new { id = RootId },
                    trashed_at = (string?)null
                });
            }

            lock (gate)
            {
                if (request.Method == HttpMethod.Get
                    && files.SingleOrDefault(file => path == $"/2.0/files/{file.Id}") is { } found)
                {
                    return Json(FileJson(found));
                }

                if (request.Method == HttpMethod.Get
                    && files.SingleOrDefault(file => path == $"/2.0/files/{file.Id}/content") is { } contentFile)
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(contentFile.Content)
                    };
                }
            }

            throw new InvalidOperationException($"Unexpected Box request: {request.Method} {request.RequestUri}");
        }

        private static HttpContent Part(MultipartFormDataContent multipart, string name) =>
            multipart.Single(part => part.Headers.ContentDisposition?.Name?.Trim('"') == name);

        private static object FileJson(BoxFile file) => new
        {
            id = file.Id,
            name = file.Name,
            type = "file",
            etag = "1",
            file_version = new { id = $"{file.Id}-version" },
            size = file.Content.LongLength,
            parent = new { id = file.ParentId },
            trashed_at = (string?)null
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        private sealed record BoxFile(string Id, string Name, byte[] Content, string ParentId);
    }

    private static string AddPayload(
        int id,
        Guid caseId,
        byte[] content,
        string semanticRole,
        long expectedCaseVersion,
        string editLeaseToken,
        string operationKey) =>
        AutomationMcpTestSupport.ToolCallPayload(
            id,
            "pegasus_document_add",
            new
            {
                caseId,
                fileName = "instruction.txt",
                mediaType = "text/plain",
                contentBase64 = Convert.ToBase64String(content),
                semanticRole,
                expectedCaseVersion,
                editLeaseToken,
                operationKey
            });
}
