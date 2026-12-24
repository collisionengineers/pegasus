using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using Pegasus.Core.Identity;
using Pegasus.Core.AiWork;
using Pegasus.Core.Operations;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;
using Pegasus.Web.Pages.Connect;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The authorization-code + PKCE flow for external MCP connectors: a member
/// of staff consents at <c>/authorize</c>, the connector exchanges the
/// code (with its client secret and PKCE verifier) for tokens that act as
/// that person, and refreshes without a new consent. The
/// DevelopmentOffline host authenticates every browser request as the seeded
/// Administrator, so the consent page is reached without a sign-in dance.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationConnectorAuthorizationTests
{
    [Theory]
    [InlineData("attention", "Needs attention")]
    [InlineData("new-cases", "New cases")]
    [InlineData("system-actions", "System Actions")]
    [InlineData("ai-actions", "AI Actions")]
    public async Task WorkCentreListReadsEachPageForAStaffConnector(string tab, string label)
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab, page = 1 }));
        var result = await ReadStructuredContentAsync(response);
        Assert.Equal(label, result.GetProperty("tab").GetString());
        Assert.Equal(1, result.GetProperty("page").GetInt32());
        Assert.Equal(JsonValueKind.Array, result.GetProperty("items").ValueKind);
        if (tab == "ai-actions") Assert.Equal(JsonValueKind.Null, result.GetProperty("pageSize").ValueKind);
        else Assert.Equal(50, result.GetProperty("pageSize").GetInt32());
    }

    [Theory]
    [InlineData("Attention", 1, "tab must be one of")]
    [InlineData("needs-attention", 1, "tab must be one of")]
    [InlineData("attention", int.MaxValue, "page must be at most")]
    public async Task WorkCentreListRefusesInvalidTabAndPage(string tab, int page, string message)
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab, page }));
        Assert.Contains(message, await ReadErrorTextAsync(response), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkCentreListRequiresCasesScope()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.JobsScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab = "new-cases" }));
        Assert.Contains("scope", await ReadErrorTextAsync(response), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkCentreNewCasesPassesTheRequestedPageAndReturnsItsRecordId()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        var feed = new RecordingRecentCases();
        using var host = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IListRecentCases>();
            services.AddSingleton<IListRecentCases>(feed);
        }));
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab = "new-cases", page = 2 }));
        var result = await ReadStructuredContentAsync(response);
        Assert.Equal(2, result.GetProperty("page").GetInt32());
        Assert.Equal(2, feed.RequestedPage);
        Assert.False(feed.MarkSeen);
        Assert.Equal(feed.CaseId, Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("recordId").GetGuid());
    }

    [Fact]
    public async Task WorkCentreListStopsReturningARecordAfterDismissal()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using (var before = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab = "new-cases" })))
        {
            var result = await ReadStructuredContentAsync(before);
            Assert.Contains(result.GetProperty("items").EnumerateArray(), item => item.GetProperty("recordId").GetGuid() == caseId);
        }
        using (var dismiss = await PostMcpAsync(client, token,
            ToolCallPayload(2, "pegasus_work_centre_dismiss", new { recordId = caseId, operationKey = "mcp:work-centre-list-dismiss" })))
        {
            _ = await ReadStructuredContentAsync(dismiss);
        }
        using var after = await PostMcpAsync(client, token,
            ToolCallPayload(3, "pegasus_work_centre_list", new { tab = "new-cases" }));
        Assert.DoesNotContain((await ReadStructuredContentAsync(after)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("recordId").GetGuid() == caseId);
    }

    [Fact]
    public async Task WorkCentreListMapsAiJobRecordAndSummary()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var job = await scope.ServiceProvider.GetRequiredService<IAiJobStore>().CreateAsync(
            new NewAiJob(AiJobKind.QueryResponse, AiJobSubjectKind.Case, caseId, "QDOS1", "A reply", null, null,
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                "work-centre-ai-row", AiJobPolicy.DefaultExpiry), CancellationToken.None);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab = "ai-actions" }));
        var row = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray(),
            item => item.GetProperty("recordId").GetGuid() == job.JobId);
        Assert.Equal(caseId, row.GetProperty("caseId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(row.GetProperty("kind").GetString()));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("owner").ValueKind);
    }

    [Theory]
    [InlineData("attention")]
    [InlineData("system-actions")]
    public async Task WorkCentreListMapsAttentionAndSystemRows(string tab)
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        var id = Guid.NewGuid();
        using var host = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IGetOperationsSnapshot>();
            services.AddSingleton<IGetOperationsSnapshot>(new StubAttention(id));
            services.RemoveAll<IListSystemActions>();
            services.AddSingleton<IListSystemActions>(new StubSystemActions(id));
        }));
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.CasesScope);
        using var response = await PostMcpAsync(client, token,
            ToolCallPayload(1, "pegasus_work_centre_list", new { tab }));
        var row = Assert.Single((await ReadStructuredContentAsync(response)).GetProperty("items").EnumerateArray());
        Assert.Equal(id, row.GetProperty("recordId").GetGuid());
        Assert.False(string.IsNullOrEmpty(row.GetProperty("kind").GetString()));
        Assert.Equal("QDOS1", row.GetProperty("reference").GetString());
    }

    private sealed class StubAttention(Guid id) : IGetOperationsSnapshot
    {
        public Task<OperationsSnapshot> ExecuteAsync(ActionActor actor, CancellationToken cancellationToken = default) =>
            ExecuteAsync(new NeedsAttentionQuery(actor), cancellationToken);
        public Task<OperationsSnapshot> ExecuteAsync(NeedsAttentionQuery query, CancellationToken cancellationToken = default)
        {
            var row = new NeedsAttentionItem(NeedsAttentionKind.Triage, id, "QDOS1", "Triage", null,
                "Open", NeedsAttentionPriority.Normal, "Office", null, null, null, null);
            return Task.FromResult(new OperationsSnapshot(DateTimeOffset.UtcNow, 1, 0, [], new CaseStageCounts(0, 0, 0, 0), [row]));
        }
    }

    private sealed class StubSystemActions(Guid id) : IListSystemActions
    {
        public Task<SystemActionPage> ExecuteAsync(ActionActor actor, SystemActionFilter filter, string? search,
            int page, CancellationToken cancellationToken, DateTimeOffset? asOfUtc = null) =>
            Task.FromResult(new SystemActionPage([new SystemActionRow(id, SystemActionKind.AutoMatchedMail,
                Guid.NewGuid(), "QDOS1", null, null, null, DateTimeOffset.UtcNow, null, false)],
                page, 50, 1, new Dictionary<SystemActionKind, int>()));
    }

    private sealed class RecordingRecentCases : IListRecentCases
    {
        public Guid CaseId { get; } = Guid.NewGuid();
        public int RequestedPage { get; private set; }
        public bool MarkSeen { get; private set; }
        public Task<RecentCasesFeed> ExecuteAsync(ActionActor actor, int page, bool markSeen,
            CaseArrival? arrival, string? search, CancellationToken cancellationToken, DateTimeOffset? asOfUtc = null)
        {
            RequestedPage = page;
            MarkSeen = markSeen;
            var row = new RecentCaseRow(CaseId, "QDOS1", null, null, "QDOS", DateTimeOffset.UtcNow, CaseArrival.Email);
            return Task.FromResult(new RecentCasesFeed(new RecentCasesPage([row], page, 50, 51), DateTimeOffset.UtcNow, null));
        }
    }

    [Fact]
    public async Task ReportMarkThroughStaffConnectorPersistsTheStaffAndConnectorIdentity()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var db = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {nameof(CaseLifecycleState.ReportPreparation)}, AssignedEngineerId = {DevelopmentOfflineIdentity.AdministratorId} WHERE CaseId = {caseId}");
        }
        var generationId = await SeedConfirmedAssessmentReportAsync(mcpFactory, caseId);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        var (verifier, challenge) = Pkce();
        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.documents"));
        var html = await consent.Content.ReadAsStringAsync();
        using var approval = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
        var code = ParseQuery(approval.Headers.Location!)["code"]!;
        using var tokenResponse = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        using var tokenJson = JsonDocument.Parse(await tokenResponse.Content.ReadAsStringAsync());
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;
        var version = await GetWorkflowVersionAsync(mcpFactory, caseId);

        using var marked = await PostMcpAsync(connector, accessToken, ToolCallPayload(73, "pegasus_report_action", new
        {
            caseId,
            expectedVersion = version,
            operationKey = "mcp:connector-mark-report-sent",
            action = "mark_report_sent",
            work = "current",
            generationId,
            channel = "WhatsApp"
        }));
        var result = await ReadStructuredContentAsync(marked);
        Assert.Equal("mark_report_sent", result.GetProperty("action").GetString());
        await using var verifyScope = mcpFactory.Services.CreateAsyncScope();
        await using var verify = await verifyScope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var declaration = await verify.CaseDeclaredReportSends.SingleAsync(item => item.WorkId == caseId);
        Assert.Equal(nameof(ActorKind.Staff), declaration.MarkedByKind);
        Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), declaration.MarkedBySubjectId);
        Assert.True(declaration.MarkedViaConnector);
    }

    /// <summary>
    /// Every scope the server lists has its consent sentence, so the
    /// consent page never shows a raw key; the Glass's scope's is the
    /// operator's.
    /// </summary>
    [Fact]
    public void EveryScopeHasAConsentDescription()
    {
        Assert.All(
            AutomationMcp.Scopes,
            scope => Assert.False(string.IsNullOrWhiteSpace(AuthorizeModel.ScopeDescriptions.GetValueOrDefault(scope))));
        Assert.Equal(
            "Start, build, save and close Glass's estimates under your Glass's login; a saved estimate lands as a Draft repair spec.",
            AuthorizeModel.ScopeDescriptions[AutomationMcp.GlassScope]);
    }

    [Fact]
    public async Task AdministrationHealthReadsTheConfiguredClientRegistryAfterEachChange()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        var administrator = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        foreach (var enabled in new[] { true, false, true })
        {
            await using (var scope = mcpFactory.Services.CreateAsyncScope())
            {
                var registry = scope.ServiceProvider.GetRequiredService<AutomationClientRegistry>();
                await registry.SetEnabledAsync(
                    enabled, administrator, "Verify configured health state", Guid.NewGuid().ToString("N"), default);
            }
            await using (var scope = mcpFactory.Services.CreateAsyncScope())
            {
                var status = scope.ServiceProvider.GetRequiredService<Pegasus.Core.Operations.IAutomationIngressStatusQueries>();
                Assert.IsType<AutomationIngressStatusQueries>(status);
                Assert.Equal(enabled, await status.IsEnabledAsync(default));
            }
            using var response = await browser.GetAsync("/Administration/Health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync();
            var automationStart = html.IndexOf("Automation clients", StringComparison.Ordinal);
            Assert.True(automationStart >= 0, "Service health must include Automation clients.");
            var automationEnd = html.IndexOf("</tr>", automationStart, StringComparison.Ordinal);
            Assert.True(automationEnd > automationStart, "The Automation clients health row must close.");
            var automationRow = html[automationStart..automationEnd];
            Assert.Contains(enabled ? "Working" : "No recorded activity", automationRow, StringComparison.Ordinal);
            Assert.DoesNotContain("Automation ingress", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SeparateConsentsAreRecordedUnderThePersonInTheConnectorsArea()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);

        for (var index = 0; index < 2; index++)
        {
            var (verifier, challenge) = Pkce();
            using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
            var html = await consent.Content.ReadAsStringAsync();
            using var approval = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
            Assert.Equal(HttpStatusCode.Redirect, approval.StatusCode);
            var code = ParseQuery(approval.Headers.Location!)["code"]!;
            using var tokens = await connector.PostAsync(
                AutomationMcp.TokenEndpointPath,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = ConnectorRedirectUri,
                    ["client_id"] = ClientId,
                    ["client_secret"] = ClientSecret
                }));
            using var json = JsonDocument.Parse(await tokens.Content.ReadAsStringAsync());
            var accessToken = json.RootElement.GetProperty("access_token").GetString()!;
            using var call = await PostMcpAsync(connector, accessToken, ToolCallPayload(
                90 + index, "pegasus_case_search", new { query = $"no-match-{index}" }));
            Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        }

        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(DISTINCT AggregateId) FROM ActionHistory
            WHERE EventKind = N'automation_connector_authorized'
              AND AggregateId LIKE N'grant:%'
              AND Outcome = N'Succeeded'
            """));
        Assert.Equal(2, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'{AutomationClientRegistry.ConnectorAggregateType}'
              AND EventKind = N'pegasus_case_search'
              AND ActorKind = N'Staff'
              AND ActorSubjectId = N'{DevelopmentOfflineIdentity.AdministratorId:D}'
              AND Outcome = N'Succeeded'
            """));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM ActionHistory WHERE ActorKind = N'Automation'"));
    }

    private static async Task<Guid> SeedConfirmedAssessmentReportAsync(
        WebApplicationFactory<Program> factory,
        Guid caseId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var now = DateTimeOffset.UtcNow;
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var generationId = Guid.NewGuid();
        var sha256 = new string('a', 64);
        var snapshotIdentity = $"connector-mark-report:{generationId:N}";
        db.AddRange(
            new CaseDocumentEntity
            {
                Id = documentId,
                CaseId = caseId,
                Ordinal = 1,
                SourceOccurrenceIdentity = $"connector-mark-report:{generationId:N}"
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
                WorkId = caseId,
                CaseVersion = 1,
                SnapshotHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotIdentity))),
                SnapshotJson = ReportGenerationSnapshotFixture.Json(caseId, snapshotIdentity),
                TemplateVersion = "assessment-report/v1",
                RendererVersion = "renderer/v1",
                State = nameof(CaseReportGenerationState.Confirmed),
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
                OperationKey = $"connector-mark-report-artifact:{generationId:N}"
            });
        await db.SaveChangesAsync();
        return generationId;
    }

    /// <summary>
    /// A staged upload is its person's, not one grant's: each connector
    /// consents with its own grant, so a document staged under one is begun
    /// again, and added, under another of the same person.
    /// </summary>
    [Fact]
    public async Task AnUploadStagedUnderOneGrantIsUsedUnderAnotherOfTheSamePerson()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        var tokens = new List<string>();
        for (var index = 0; index < 2; index++)
        {
            var (verifier, challenge) = Pkce();
            using var consent = await browser.GetAsync(
                ConnectorAuthorizeUrl(challenge, "automation.documents"));
            var html = await consent.Content.ReadAsStringAsync();
            using var approval = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
            var code = ParseQuery(approval.Headers.Location!)["code"]!;
            using var exchanged = await connector.PostAsync(
                AutomationMcp.TokenEndpointPath,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = ConnectorRedirectUri,
                    ["client_id"] = ClientId,
                    ["client_secret"] = ClientSecret
                }));
            using var json = JsonDocument.Parse(await exchanged.Content.ReadAsStringAsync());
            tokens.Add(json.RootElement.GetProperty("access_token").GetString()!);
        }

        var document = Encoding.UTF8.GetBytes(new string('p', 70_000));
        const string operationKey = "mcp:upload-across-grants";
        var uploadId = await StageUploadAsync(connector, tokens[0], document, operationKey);
        using (var begin = await PostMcpAsync(connector, tokens[1], ToolCallPayload(
            30,
            "pegasus_upload_begin",
            new { totalBytes = document.Length, sha256 = Sha256Hex(document), operationKey })))
        {
            var ticket = await ReadStructuredContentAsync(begin);
            Assert.Equal(uploadId, ticket.GetProperty("uploadId").GetGuid());
            Assert.True(ticket.GetProperty("isReplay").GetBoolean());
            Assert.Equal(2, ticket.GetProperty("receivedParts").GetArrayLength());
        }

        using var add = await PostMcpAsync(connector, tokens[1], ToolCallPayload(
            31,
            "pegasus_document_add",
            new
            {
                caseId,
                fileName = "staged.txt",
                mediaType = "text/plain",
                semanticRole = "Other",
                expectedCaseVersion = 0,
                operationKey = "mcp:upload-across-grants-add",
                uploadId
            }));
        var added = await ReadStructuredContentAsync(add);
        Assert.Equal(Sha256Hex(document), added.GetProperty("sha256").GetString(), ignoreCase: true);
    }

    [Fact]
    public async Task AdministratorConsentIssuesCodeThenTokensThatReachMcpAndRefresh()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        var (verifier, challenge) = Pkce();

        // Consent page: the Administrator sees the connector and the scopes.
        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.assessment automation.cases automation.documents"));
        var html = await consent.Content.ReadAsStringAsync();
        Assert.True(consent.StatusCode == HttpStatusCode.OK, $"{(int)consent.StatusCode}: {html}");
        Assert.Contains("connector.example", html, StringComparison.Ordinal);
        Assert.Contains(
            "The connector will act in Pegasus as you within the scopes ticked below. "
            + "Everything it does is recorded under your name and marked Connector.",
            html,
            StringComparison.Ordinal);
        Assert.Contains($"<dd>{DevelopmentOfflineIdentity.UserName}</dd>", html, StringComparison.Ordinal);
        // Each requested scope reads as its description alone (v41 S5), ticked.
        Assert.Contains($"<span>{AuthorizeModel.ScopeDescriptions[AutomationMcp.CasesScope]}</span>", html, StringComparison.Ordinal);
        Assert.Contains($"<span>{AuthorizeModel.ScopeDescriptions[AutomationMcp.DocumentsScope]}</span>", html, StringComparison.Ordinal);
        Assert.Contains($"<span>{AuthorizeModel.ScopeDescriptions[AutomationMcp.AssessmentScope]}</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(AuthorizeModel.ScopeDescriptions[AutomationMcp.IntakeScope], html, StringComparison.Ordinal);

        // Approve: OpenIddict redirects back to the exact registered URI with the code.
        using var approve = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
        Assert.True(approve.StatusCode == HttpStatusCode.Redirect, $"{(int)approve.StatusCode}: {await approve.Content.ReadAsStringAsync()}");
        var location = approve.Headers.Location!;
        Assert.StartsWith(ConnectorRedirectUri, location.AbsoluteUri, StringComparison.Ordinal);
        var callback = ParseQuery(location);
        Assert.Equal(ConnectorState, callback["state"]);
        Assert.False(string.IsNullOrEmpty(callback["code"]));

        // Exchange: code + verifier + client secret.
        using var tokens = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = callback["code"]!,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var tokenBody = await tokens.Content.ReadAsStringAsync();
        Assert.True(tokens.IsSuccessStatusCode, tokenBody);
        using var tokenJson = JsonDocument.Parse(tokenBody);
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;
        var refreshToken = tokenJson.RootElement.GetProperty("refresh_token").GetString();
        Assert.False(string.IsNullOrEmpty(refreshToken));

        // The token lists the tools of its three consented scopes and no other.
        string[] expected =
        [
            "pegasus_assessment_get",
            "pegasus_assessment_update",
            "pegasus_case_action",
            "pegasus_case_activity_action",
            "pegasus_case_activity_get",
            "pegasus_case_get",
            "pegasus_case_note_add",
            "pegasus_case_query",
            "pegasus_case_search",
            "pegasus_case_task_action",
            "pegasus_case_task_list",
            "pegasus_case_update_details",
            "pegasus_directory_search",
            "pegasus_document_action",
            "pegasus_document_add",
            "pegasus_document_download",
            "pegasus_document_download_batch",
            "pegasus_edit_begin",
            "pegasus_edit_end",
            "pegasus_edit_renew",
            "pegasus_estimate_act",
            "pegasus_estimate_get",
            "pegasus_estimate_import",
            "pegasus_estimate_list",
            "pegasus_estimate_preview",
            "pegasus_estimate_save",
            "pegasus_image_preparation_get",
            "pegasus_image_prepare",
            "pegasus_market_research_submit",
            "pegasus_photo_link_action",
            "pegasus_photo_link_get",
            "pegasus_photo_link_list",
            "pegasus_report_action",
            "pegasus_report_artifact_download",
            "pegasus_report_list",
            "pegasus_report_wording_get",
            "pegasus_report_wording_save",
            "pegasus_session_get",
            "pegasus_standing_photo_link_list",
            "pegasus_upload_begin",
            "pegasus_upload_part",
            "pegasus_valuation_get",
            "pegasus_valuation_list",
            "pegasus_valuation_preview",
            "pegasus_valuation_save",
            "pegasus_vocabulary_get",
            "pegasus_work_centre_dismiss",
            "pegasus_work_centre_list"
        ];
        using (var list = await PostMcpAsync(connector, accessToken, ToolsListPayload(1)))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var document = await ReadJsonRpcAsync(list);
            Assert.Equal(
                expected,
                document.RootElement.GetProperty("result")
                    .GetProperty("tools")
                    .EnumerateArray()
                    .Select(tool => tool.GetProperty("name").GetString())
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray());
        }

        // Refresh: a new access token without a new consent.
        using var refreshed = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken!,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var refreshedBody = await refreshed.Content.ReadAsStringAsync();
        Assert.True(refreshed.IsSuccessStatusCode, refreshedBody);
        using var refreshedJson = JsonDocument.Parse(refreshedBody);
        var refreshedAccess = refreshedJson.RootElement.GetProperty("access_token").GetString()!;
        using (var list = await PostMcpAsync(connector, refreshedAccess, ToolsListPayload(3)))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        // The Administrator's decision is permanent history.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind = N'automation_connector_authorized'
              AND AggregateId LIKE N'grant:%'
              AND Outcome = N'Succeeded'
              AND Reason LIKE N'Connector https://connector.example%automation.cases automation.documents%'
              AND Reason LIKE N'%automation.assessment%'
            """));
    }

    /// <summary>
    /// The grant holds the scopes the Administrator left
    /// ticked. With Sending unticked the token lists no send tool, a send is
    /// refused by scope, and the decision records the granted scope alone.
    /// </summary>
    [Fact]
    public async Task TheGrantHoldsOnlyTheScopesLeftTicked()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        var (verifier, challenge) = Pkce();

        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases automation.send"));
        var html = await consent.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
        // Each requested scope is a ticked box carrying the identifier as its
        // value and posting with the consent form; the words stay the description.
        foreach (var scope in new[] { AutomationMcp.CasesScope, AutomationMcp.SendScope })
        {
            Assert.Contains(
                $"name=\"ApprovedScopes\" value=\"{scope}\" form=\"consent-form\" checked",
                html,
                StringComparison.Ordinal);
        }

        using var approve = await browser.PostAsync(
            AuthorizeHandlerUrl("Accept"),
            ConsentForm(html, [AutomationMcp.CasesScope]));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        using var tokens = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = ParseQuery(approve.Headers.Location!)["code"]!,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var tokenBody = await tokens.Content.ReadAsStringAsync();
        Assert.True(tokens.IsSuccessStatusCode, tokenBody);
        using var tokenJson = JsonDocument.Parse(tokenBody);
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;

        // A token response naming its scopes names the narrower grant
        // (RFC 6749 section 3.3).
        if (tokenJson.RootElement.TryGetProperty("scope", out var scopeParameter))
        {
            var granted = (scopeParameter.GetString() ?? string.Empty).Split(' ');
            Assert.Contains(AutomationMcp.CasesScope, granted);
            Assert.DoesNotContain(AutomationMcp.SendScope, granted);
        }

        // The list holds the cases tools and no send tool.
        using (var list = await PostMcpAsync(connector, accessToken, ToolsListPayload(1)))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var document = await ReadJsonRpcAsync(list);
            var names = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString())
                .ToArray();
            Assert.Equal(22, names.Length);
            Assert.Contains("pegasus_case_search", names);
            Assert.Contains("pegasus_work_centre_list", names);
            Assert.Contains("pegasus_case_task_list", names);
            Assert.Contains("pegasus_case_task_action", names);
            Assert.Contains("pegasus_case_activity_get", names);
            Assert.Contains("pegasus_case_activity_action", names);
            Assert.Contains("pegasus_standing_photo_link_list", names);
            Assert.DoesNotContain("pegasus_mail_send", names);
            Assert.DoesNotContain("pegasus_report_send", names);
        }

        // A send is refused by scope before anything runs.
        using (var send = await PostMcpAsync(connector, accessToken, ToolCallPayload(2, "pegasus_report_send", new
        {
            caseId = Guid.NewGuid(),
            expectedVersion = 0,
            operationKey = "mcp:unticked-send",
            coveringMessage = "Please find our report attached."
        })))
        {
            await AssertScopeDeniedAsync(send, AutomationMcp.SendScope);
        }

        // The decision records the granted scope alone.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind = N'automation_connector_authorized'
              AND AggregateId LIKE N'grant:%'
              AND Outcome = N'Succeeded'
              AND Reason LIKE N'Connector https://connector.example%automation.cases%'
              AND Reason NOT LIKE N'%automation.send%'
            """));
    }

    /// <summary>
    /// Approving with no scope ticked is the refusal the
    /// Refuse button records, and the connector receives access_denied.
    /// </summary>
    [Fact]
    public async Task ApprovingWithNoScopeTickedIsARefusal()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        var (_, challenge) = Pkce();

        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
        var html = await consent.Content.ReadAsStringAsync();
        using var approve = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html, []));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        var callback = ParseQuery(approve.Headers.Location!);
        Assert.Equal("access_denied", callback["error"]);
        Assert.Equal(ConnectorState, callback["state"]);
        Assert.False(callback.ContainsKey("code"));

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind = N'automation_connector_denied' AND Outcome = N'Denied'
            """));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind = N'automation_connector_authorized'
            """));
    }

    /// <summary>
    /// Stated from the code: a token carries the shared
    /// audience, its scopes and its grant, never a path, so the one server
    /// takes a token whose consent predates it and a refresh naming /mcp or
    /// no resource.
    /// </summary>
    [Fact]
    public async Task ARefreshNamingMcpOrNoResourceServesTheOneServer()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);

        var (verifier, challenge) = Pkce();
        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases automation.documents"));
        var html = await consent.Content.ReadAsStringAsync();
        using var approve = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
        using var exchange = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = ParseQuery(approve.Headers.Location!)["code"]!,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var exchangeBody = await exchange.Content.ReadAsStringAsync();
        Assert.True(exchange.IsSuccessStatusCode, exchangeBody);
        using var tokens = JsonDocument.Parse(exchangeBody);
        var accessToken = tokens.RootElement.GetProperty("access_token").GetString()!;
        var refreshToken = tokens.RootElement.GetProperty("refresh_token").GetString()!;
        using (var list = await PostMcpAsync(connector, accessToken, ToolsListPayload(1)))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        // A refresh naming /mcp works, and so does one naming no resource.
        var rpcId = 2;
        foreach (var resource in new[] { "http://localhost/mcp", null })
        {
            using var refreshed = await RefreshAsync(connector, refreshToken, resource);
            var refreshedBody = await refreshed.Content.ReadAsStringAsync();
            Assert.True(refreshed.IsSuccessStatusCode, refreshedBody);
            using var refreshedTokens = JsonDocument.Parse(refreshedBody);
            refreshToken = refreshedTokens.RootElement.GetProperty("refresh_token").GetString() ?? refreshToken;
            using var list = await PostMcpAsync(
                connector,
                refreshedTokens.RootElement.GetProperty("access_token").GetString()!,
                ToolsListPayload(rpcId++));
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }
    }

    [Fact]
    public async Task AccessAndRefreshTokensSurviveAHostRestartWithSharedPersistentCredentials()
    {
        using var signing = Certificate(
            "persistent-signing",
            new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var encryption = Certificate(
            "persistent-encryption",
            new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var baseFactory = new IntakeWebApplicationFactory(TimeProvider.System);
        string accessToken;
        string refreshToken;

        using (var firstHost = WithPersistentOAuthCredentials(baseFactory, signing, encryption))
        using (var browser = CreateBrowser(firstHost))
        using (var connector = CreateConnector(firstHost))
        {
            var (verifier, challenge) = Pkce();
            using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
            var html = await consent.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, consent.StatusCode);
            using var approval = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
            var code = ParseQuery(approval.Headers.Location!)["code"]!;
            using var exchange = await connector.PostAsync(
                AutomationMcp.TokenEndpointPath,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = ConnectorRedirectUri,
                    ["client_id"] = ClientId,
                    ["client_secret"] = ClientSecret
                }));
            var body = await exchange.Content.ReadAsStringAsync();
            Assert.True(exchange.IsSuccessStatusCode, body);
            using var tokens = JsonDocument.Parse(body);
            accessToken = tokens.RootElement.GetProperty("access_token").GetString()!;
            refreshToken = tokens.RootElement.GetProperty("refresh_token").GetString()!;
        }

        using var secondHost = WithPersistentOAuthCredentials(baseFactory, signing, encryption);
        using var secondConnector = CreateConnector(secondHost);
        using (var originalAccess = await PostMcpAsync(
            secondConnector, accessToken, ToolsListPayload(401)))
        {
            Assert.Equal(HttpStatusCode.OK, originalAccess.StatusCode);
        }

        using var refresh = await secondConnector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var refreshBody = await refresh.Content.ReadAsStringAsync();
        Assert.True(refresh.IsSuccessStatusCode, refreshBody);
        using var refreshedTokens = JsonDocument.Parse(refreshBody);
        var rotatedRefreshToken = refreshedTokens.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refreshToken, rotatedRefreshToken);

        using var rotatedRefresh = await secondConnector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = rotatedRefreshToken,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var rotatedRefreshBody = await rotatedRefresh.Content.ReadAsStringAsync();
        Assert.True(rotatedRefresh.IsSuccessStatusCode, rotatedRefreshBody);
        using var rotatedTokens = JsonDocument.Parse(rotatedRefreshBody);
        var rotatedAccessToken = rotatedTokens.RootElement.GetProperty("access_token").GetString()!;
        using var rotatedAccess = await PostMcpAsync(
            secondConnector, rotatedAccessToken, ToolsListPayload(402));
        Assert.Equal(HttpStatusCode.OK, rotatedAccess.StatusCode);
    }

    [Fact]
    public async Task RefusedConsentReturnsAccessDeniedAndIsRecorded()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        var (_, challenge) = Pkce();

        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
        var html = await consent.Content.ReadAsStringAsync();
        using var deny = await browser.PostAsync(AuthorizeHandlerUrl("Deny"), ConsentForm(html));
        Assert.Equal(HttpStatusCode.Redirect, deny.StatusCode);
        var callback = ParseQuery(deny.Headers.Location!);
        Assert.Equal("access_denied", callback["error"]);
        Assert.Equal(ConnectorState, callback["state"]);
        Assert.False(callback.ContainsKey("code"));

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind = N'automation_connector_denied' AND Outcome = N'Denied'
            """));
    }

    [Fact]
    public async Task UnregisteredRedirectUriAndMissingPkceAreRefusedBeforeConsent()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        var (_, challenge) = Pkce();

        using (var wrongRedirect = await browser.GetAsync(
            ConnectorAuthorizeUrl(challenge, "automation.cases", redirectUri: "https://evil.example/callback")))
        {
            // OpenIddict refuses to redirect to an unregistered URI: no consent
            // page, and no code ever leaves the server.
            Assert.NotEqual(HttpStatusCode.Redirect, wrongRedirect.StatusCode);
            var body = await wrongRedirect.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Authorise the connector", body, StringComparison.Ordinal);
        }

        using (var noPkce = await browser.GetAsync(ConnectorAuthorizeUrl(challenge: null, "automation.cases")))
        {
            var body = await noPkce.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Authorise the connector", body, StringComparison.Ordinal);
            if (noPkce.StatusCode == HttpStatusCode.Redirect)
            {
                Assert.Equal("invalid_request", ParseQuery(noPkce.Headers.Location!)["error"]);
            }
        }
    }

    /// <summary>
    /// The connector is the person: the session names them, and a note it adds
    /// is theirs on the Case, carrying the connector's mark, which a note they
    /// add from Pegasus Desktop does not.
    /// </summary>
    [Fact]
    public async Task AConnectorsCallIsThePersonsAndItsCaseHistoryIsMarked()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = DesktopSignInTestSupport.WithDesktopSignIn(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = CreateConnector(host);
        var staffId = await DesktopSignInTestSupport.CreateStaffAsync(host, "connector-engineer", StaffRole.Engineer);
        using var browser = CreateBrowser(host);
        await DesktopSignInTestSupport.SignInAsync(browser, "connector-engineer");
        var (connectorToken, _) = await ConnectorTokensAsync(browser, client, AutomationMcp.CasesScope);
        using var desktop = await DesktopSignInTestSupport.SignInFromDesktopAsync(browser, client);
        var desktopToken = desktop.RootElement.GetProperty("access_token").GetString()!;

        using (var session = await PostMcpAsync(client, connectorToken, ToolCallPayload(1, "pegasus_session_get", new { })))
        {
            var who = await ReadStructuredContentAsync(session);
            Assert.Equal(nameof(ActorKind.Staff), who.GetProperty("actorKind").GetString());
            Assert.Equal(staffId, who.GetProperty("staffId").GetGuid());
            Assert.Equal("connector-engineer", who.GetProperty("userName").GetString());
            Assert.Equal(nameof(StaffRole.Engineer), who.GetProperty("role").GetString());
        }

        foreach (var (token, note) in new[] { (connectorToken, "From the connector."), (desktopToken, "From the desktop.") })
        {
            using var noted = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_note_add", new
            {
                caseId,
                operationKey = "mcp:" + Guid.NewGuid().ToString("N"),
                note
            }));
            _ = await ReadStructuredContentAsync(noted);
        }

        var database = await factory.DatabaseAsync;
        foreach (var (note, marked) in new[] { ("From the connector.", 1), ("From the desktop.", 0) })
        {
            Assert.Equal(1, await database.ScalarAsync<int>(
                $"""
                SELECT COUNT(*) FROM CaseWorkflowEvents
                WHERE CaseId = '{caseId:D}'
                  AND ActorKind = N'Staff'
                  AND ActorSubjectId = N'{staffId:D}'
                  AND Reason = N'{note}'
                  AND ViaConnector = {marked}
                """));
        }

        // The Notes tab shows the tag beside the person's name on that note alone.
        using var page = await browser.GetAsync($"/Cases/{caseId:D}?section=notes");
        var html = await page.Content.ReadAsStringAsync();
        Assert.True(page.StatusCode == HttpStatusCode.OK, $"{(int)page.StatusCode}: {html}");
        Assert.Contains("From the desktop.", html, StringComparison.Ordinal);
        Assert.Equal(2, html.Split($">{OperatorLabels.Connector.Tag}<").Length);
    }

    /// <summary>
    /// One pegasus_edit_begin carries several of the connector's writes: it
    /// resumes the lease its person holds and no write ends it. The person's
    /// own window, which read the Case before those writes, is refused as
    /// changed, and pegasus_edit_end leaves the Case free.
    /// </summary>
    [Fact]
    public async Task AConnectorsLeaseStandsAcrossItsWritesAndItsPersonsStalePageIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = DesktopSignInTestSupport.WithDesktopSignIn(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = CreateConnector(host);
        var staffId = await DesktopSignInTestSupport.CreateStaffAsync(host, "connector-editor", StaffRole.User);
        using var browser = CreateBrowser(host);
        await DesktopSignInTestSupport.SignInAsync(browser, "connector-editor");
        var (connectorToken, _) = await ConnectorTokensAsync(
            browser, client, $"{AutomationMcp.CasesScope} {AutomationMcp.DocumentsScope}");

        string pageToken;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, 0, ActionActor.Staff(staffId, [StaffRole.User]), "browser-edit-1"),
                CancellationToken.None);
            pageToken = lease.Token;
        }

        var begun = await BeginEditAsync(client, connectorToken, caseId, 0, rpcId: 1);
        Assert.Equal(pageToken, begun.LeaseToken);

        object AddDocument(string name, long version) => new
        {
            caseId,
            fileName = name + ".txt",
            mediaType = "text/plain",
            contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(name)),
            semanticRole = "Other",
            expectedCaseVersion = version,
            operationKey = "mcp:" + name,
            editLeaseToken = begun.LeaseToken
        };
        foreach (var name in new[] { "connector-first", "connector-second" })
        {
            using var written = await PostMcpAsync(client, connectorToken, ToolCallPayload(
                2, "pegasus_document_add", AddDocument(name, await GetWorkflowVersionAsync(host, caseId))));
            Assert.False((await ReadStructuredContentAsync(written)).GetProperty("isReplay").GetBoolean());
        }

        var after = await GetWorkflowVersionAsync(host, caseId);
        Assert.True(after > begun.CaseVersion, "The connector's writes must move the Case version.");
        // The person's own window is a write from their page, which no assistant made.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<CaseVersionConflictException>(() =>
                scope.ServiceProvider.GetRequiredService<IAddCaseDocument>().ExecuteAsync(
                    new AddCaseDocumentCommand(
                        caseId, "person-stale.txt", "text/plain", "person-stale"u8.ToArray(),
                        DocumentSemanticRole.Other, DocumentSource.StaffUpload, "browser-person-stale",
                        ActionActor.Staff(staffId, [StaffRole.User]), "browser-person-stale-1",
                        begun.CaseVersion, begun.LeaseToken),
                    CancellationToken.None));
        }
        Assert.Equal(after, await GetWorkflowVersionAsync(host, caseId));

        using (var ended = await PostMcpAsync(client, connectorToken, ToolCallPayload(4, "pegasus_edit_end", new
        {
            recordKind = "Case",
            recordId = caseId,
            editLeaseToken = begun.LeaseToken,
            operationKey = "mcp:connector-edit-end"
        })))
        {
            _ = await ReadStructuredContentAsync(ended);
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseHolder IS NOT NULL"));
    }

    /// <summary>
    /// A connector's write with no token resumes the lease its person holds, so system work that
    /// moved the Case past the version it expects does not refuse it. Once that lease is ended the
    /// same version is a fresh claim's, and is refused.
    /// </summary>
    [Fact]
    public async Task AConnectorsWriteUnderItsPersonsLeaseIsNotRefusedForAnOlderVersion()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = DesktopSignInTestSupport.WithDesktopSignIn(factory);
        var caseId = await SeedAcceptedCaseAsync(host);
        using var client = CreateConnector(host);
        var staffId = await DesktopSignInTestSupport.CreateStaffAsync(host, "connector-resumer", StaffRole.User);
        using var browser = CreateBrowser(host);
        await DesktopSignInTestSupport.SignInAsync(browser, "connector-resumer");
        var (connectorToken, _) = await ConnectorTokensAsync(
            browser, client, $"{AutomationMcp.CasesScope} {AutomationMcp.DocumentsScope}");
        var person = ActionActor.Staff(staffId, [StaffRole.User]);
        string AddDocument(int id, string name, long version) => ToolCallPayload(id, "pegasus_document_add", new
        {
            caseId,
            fileName = name + ".txt",
            mediaType = "text/plain",
            contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(name)),
            semanticRole = "Other",
            expectedCaseVersion = version,
            operationKey = "mcp:" + name
        });

        var read = await GetWorkflowVersionAsync(host, caseId);
        string pageToken;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            pageToken = (await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, read, person, "browser-resumed-edit"), CancellationToken.None)).Token;
        }
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"UPDATE CaseWorkflows SET Version = Version + 1 WHERE CaseId = '{caseId:D}'");

        using (var resumed = await PostMcpAsync(client, connectorToken, AddDocument(1, "resumed-lease", read)))
        {
            Assert.False((await ReadStructuredContentAsync(resumed)).GetProperty("isReplay").GetBoolean());
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CaseEditLeases>().ReleaseAsync(
                new(caseId, person, "browser-resumed-end", pageToken), CancellationToken.None);
        }
        using (var fresh = await PostMcpAsync(client, connectorToken, AddDocument(2, "fresh-claim", read)))
        {
            Assert.Contains("the case changed since it was read", await ReadErrorTextAsync(fresh), StringComparison.Ordinal);
        }
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflows WHERE CaseId = '{caseId:D}' AND EditLeaseHolder IS NULL"));
    }

    /// <summary>
    /// A Triage Case's scope is its person's the same way: the connector is
    /// handed the scope they hold, which is nobody's takeover, its writes
    /// leave the scope standing, and a write of theirs at the version they
    /// read before is refused as changed.
    /// </summary>
    [Fact]
    public async Task AConnectorResumesItsPersonsTriageScopeAndTheirOlderVersionIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory("Development", true);
        using var host = WithAutomationMcp(factory);
        using var client = CreateConnector(host);
        _ = await MailboxIntakeTestData.SubmitAndProcessAsync(host.Services, IntakeTestEvidence.CreateEmail(
            "triage-request.eml",
            "Triage Only Request\r\nClaimant Name: Triage Claimant\r\nClaim Number: TRIAGE-CONNECTOR\r\nVehicle Registration: AB12 CDE"));
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.IntakeScope);
        Guid triageId;
        long version;
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_triage_list", new { limit = 10 })))
        {
            var item = Assert.Single((await ReadStructuredContentAsync(listed)).GetProperty("items").EnumerateArray());
            triageId = item.GetProperty("caseId").GetGuid();
            version = item.GetProperty("version").GetInt64();
        }

        var person = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        string personsToken;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var held = await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
                new(EditScopeKind.Triage, triageId, version, person, "browser-triage-scope"),
                CancellationToken.None);
            personsToken = held.Token;
        }

        using (var begun = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_edit_begin", new
        {
            recordKind = "Triage",
            recordId = triageId,
            expectedVersion = version,
            operationKey = "mcp:connector-triage-begin"
        })))
        {
            Assert.Equal(
                personsToken, (await ReadStructuredContentAsync(begun)).GetProperty("editLeaseToken").GetString());
        }

        var current = version;
        foreach (var note in new[] { "First from the connector.", "Second from the connector." })
        {
            using var noted = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_triage_note_add", new
            {
                caseId = triageId,
                expectedVersion = current,
                note,
                editLeaseToken = personsToken,
                operationKey = "mcp:" + Guid.NewGuid().ToString("N")
            }));
            current = (await ReadStructuredContentAsync(noted))
                .GetProperty("detail").GetProperty("record").GetProperty("version").GetInt64();
        }
        Assert.True(current > version, "The connector's notes must move the Triage version.");

        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_triage_note_add", new
        {
            caseId = triageId,
            expectedVersion = version,
            note = "From the version read before.",
            editLeaseToken = personsToken,
            operationKey = "mcp:connector-triage-stale"
        })))
        {
            _ = await ReadErrorTextAsync(stale);
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await Assert.ThrowsAsync<TriageVersionConflictException>(() =>
                scope.ServiceProvider.GetRequiredService<AddTriageNote>().ExecuteAsync(
                    new(triageId, version, person, "browser-triage-stale", "From the version read before.")
                    {
                        EditLeaseToken = personsToken
                    },
                    CancellationToken.None));
        }

        var database = await factory.DatabaseAsync;
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM TriageHistory WHERE TriageCaseId = '{triageId:D}' AND EventType = N'edit_lease_taken_over'"));
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM TriageHistory WHERE TriageCaseId = '{triageId:D}' AND ViaConnector = 1"));
    }

    /// <summary>
    /// A connector takes an AI job as an Automation client: the job is held
    /// under the grant, so another connector of the same person is refused it,
    /// and what is recorded is the person's.
    /// </summary>
    [Fact]
    public async Task AConnectorTakesAnAiJobUnderItsGrant()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory);
        using var client = CreateConnector(host);
        var token = await ConnectorTokenAsync(host, client, AutomationMcp.JobsScope);
        var otherToken = await ConnectorTokenAsync(host, client, AutomationMcp.JobsScope);
        Guid jobId;
        using (var created = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_ai_job_create", new
        {
            kind = "UnidentifiedQueuePass",
            instruction = "Work the open Unidentified items.",
            operationKey = "mcp:connector-job-1"
        })))
        {
            jobId = (await ReadStructuredContentAsync(created)).GetProperty("jobId").GetGuid();
        }

        long version;
        using (var taken = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_ai_job_transition", new
        {
            jobId,
            expectedVersion = 0,
            action = "Take",
            operationKey = "mcp:connector-job-take"
        })))
        {
            var job = await ReadStructuredContentAsync(taken);
            Assert.Equal("Taken", job.GetProperty("state").GetString());
            version = job.GetProperty("version").GetInt64();
        }

        using (var refused = await PostMcpAsync(client, otherToken, ToolCallPayload(3, "pegasus_ai_job_transition", new
        {
            jobId,
            expectedVersion = version,
            action = "Release",
            operationKey = "mcp:connector-job-other-release"
        })))
        {
            _ = await ReadErrorTextAsync(refused);
        }

        using (var released = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_ai_job_transition", new
        {
            jobId,
            expectedVersion = version,
            action = "Release",
            operationKey = "mcp:connector-job-release"
        })))
        {
            Assert.Equal("Queued", (await ReadStructuredContentAsync(released)).GetProperty("state").GetString());
        }
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            "SELECT COUNT(*) FROM ActionHistory WHERE ActorKind = N'Automation'"));
    }

    /// <summary>
    /// The grant is its person's account's: signing them out, disabling the
    /// account and stopping the Automation client each refuse the next call,
    /// and the first two refuse the next refresh too.
    /// </summary>
    [Theory]
    [InlineData("signed-out")]
    [InlineData("disabled")]
    [InlineData("stopped")]
    public async Task AConnectorIsRefusedAtTheNextCall(string ending)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = DesktopSignInTestSupport.WithDesktopSignIn(factory);
        using var client = CreateConnector(host);
        var staffId = await DesktopSignInTestSupport.CreateStaffAsync(host, "connector-leaver", StaffRole.User);
        using var browser = CreateBrowser(host);
        await DesktopSignInTestSupport.SignInAsync(browser, "connector-leaver");
        var (accessToken, refreshToken) = await ConnectorTokensAsync(browser, client, AutomationMcp.CasesScope);
        using (var before = await PostMcpAsync(
            client, accessToken, ToolCallPayload(1, "pegasus_case_search", new { query = "no-match" })))
        {
            _ = await ReadStructuredContentAsync(before);
        }

        var version = await DesktopSignInTestSupport.VersionAsync(host, staffId);
        var operationKey = DesktopSignInTestSupport.OperationKey();
        switch (ending)
        {
            case "disabled":
                await DesktopSignInTestSupport.AdministerAsync<IDisableStaffAccount>(host, service => service.ExecuteAsync(
                    new(DesktopSignInTestSupport.Administrator, staffId, "Left the company", operationKey, version),
                    CancellationToken.None));
                break;
            case "signed-out":
                await DesktopSignInTestSupport.AdministerAsync<IForceStaffLogout>(host, service => service.ExecuteAsync(
                    new(DesktopSignInTestSupport.Administrator, staffId, "Lost laptop", operationKey, version),
                    CancellationToken.None));
                break;
            default:
                await DesktopSignInTestSupport.AdministerAsync<AutomationClientRegistry>(host, registry => registry.SetEnabledAsync(
                    enabled: false,
                    DesktopSignInTestSupport.Administrator,
                    "Integration-test kill switch",
                    operationKey,
                    CancellationToken.None));
                break;
        }

        var reason = ending == "stopped" ? "automation_client_disabled" : AutomationMcp.ConnectorAccessDenied;
        using (var refused = await PostMcpAsync(
            client, accessToken, ToolCallPayload(2, "pegasus_case_search", new { query = "no-match" })))
        {
            Assert.Contains(
                ending == "stopped"
                    ? "The Automation client registration is disabled."
                    : "The automation authorization is not valid.",
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }

        // The refusal is recorded once, under the person.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM SecurityEvents
            WHERE ReasonCode = N'{reason}'
              AND Outcome = N'Denied'
              AND ActorKind = N'Staff'
              AND ActorSubjectId = N'{staffId:D}'
            """));
        using var refresh = await RefreshAsync(client, refreshToken, null);
        Assert.False(refresh.IsSuccessStatusCode);
    }

    /// <summary>
    /// A connector's grant that names no person, as the Automation client's
    /// grants did before a connector acted as its person, issues no token and
    /// reaches no tool: the person approves the connector again.
    /// </summary>
    [Theory]
    [InlineData(OpenIddictServerEndpointType.Authorization)]
    [InlineData(OpenIddictServerEndpointType.Token)]
    public async Task AGrantThatNamesNoPersonIsRefused(OpenIddictServerEndpointType issuedAt)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithAutomationMcp(factory).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddOpenIddict().AddServer(options =>
                options.AddEventHandler<OpenIddictServerEvents.ProcessSignInContext>(handler =>
                    handler.SetOrder(int.MinValue).UseInlineHandler(context =>
                    {
                        if (context.EndpointType == issuedAt && context.Principal is { } principal)
                        {
                            principal.RemoveClaims(AutomationMcp.StaffStampClaim);
                            principal.RemoveClaims(AutomationMcp.ConnectorClientClaim);
                            principal.SetClaim(OpenIddictConstants.Claims.Subject, ClientId);
                        }

                        return default;
                    })))));
        using var browser = CreateBrowser(host);
        using var connector = CreateConnector(host);

        using var exchanged = await ApproveConnectorAsync(browser, connector, AutomationMcp.CasesScope);
        var body = await exchanged.Content.ReadAsStringAsync();
        if (issuedAt == OpenIddictServerEndpointType.Authorization)
        {
            Assert.Equal(HttpStatusCode.BadRequest, exchanged.StatusCode);
            Assert.Contains("invalid_grant", body, StringComparison.Ordinal);
            return;
        }

        Assert.True(exchanged.IsSuccessStatusCode, body);
        using var tokens = JsonDocument.Parse(body);
        using var refused = await PostMcpAsync(
            connector,
            tokens.RootElement.GetProperty("access_token").GetString()!,
            ToolCallPayload(1, "pegasus_case_search", new { query = "no-match" }));
        Assert.Contains(
            "The automation authorization is not valid.",
            await ReadErrorTextAsync(refused),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Any member of staff, of any role, consents for the Automation client:
    /// approving issues a code that exchanges for a token acting as them with
    /// the ticked scopes' tools, refusing sends the connector access_denied, and both
    /// decisions are recorded under that person.
    /// </summary>
    [Theory]
    [InlineData(StaffRoleNames.Engineer)]
    [InlineData(StaffRoleNames.User)]
    public async Task AMemberOfStaffWhoIsNotAnAdministratorMayConsentForTheAutomationClient(string role)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            localIntakeEnabled: true,
            TimeProvider.System,
            useIntegrationTestAuthentication: true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        var staffId = await DesktopSignInTestSupport.CreateStaffAsync(
            mcpFactory, "connector-" + role, Enum.Parse<StaffRole>(role));
        browser.DefaultRequestHeaders.Add("X-Test-Roles", role);
        browser.DefaultRequestHeaders.Add("X-Test-Subject", staffId.ToString("D"));
        var (verifier, challenge) = Pkce();

        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
        var html = await consent.Content.ReadAsStringAsync();
        Assert.True(consent.StatusCode == HttpStatusCode.OK, $"{(int)consent.StatusCode}: {html}");
        using var approve = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);
        using var tokens = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = ParseQuery(approve.Headers.Location!)["code"]!,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        var tokenBody = await tokens.Content.ReadAsStringAsync();
        Assert.True(tokens.IsSuccessStatusCode, tokenBody);
        using var tokenJson = JsonDocument.Parse(tokenBody);
        var accessToken = tokenJson.RootElement.GetProperty("access_token").GetString()!;

        using (var list = await PostMcpAsync(connector, accessToken, ToolsListPayload(1)))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using var document = await ReadJsonRpcAsync(list);
            var names = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString())
                .ToArray();
            Assert.Contains("pegasus_case_search", names);
            Assert.DoesNotContain("pegasus_mail_send", names);
        }

        using (var call = await PostMcpAsync(connector, accessToken, ToolCallPayload(
            2, "pegasus_case_search", new { query = "no-match" })))
        {
            await ReadStructuredContentAsync(call);
        }

        var subject = ActionActor.Staff(staffId, [Enum.Parse<StaffRole>(role)]).SubjectId;
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'{AutomationClientRegistry.ConnectorAggregateType}'
              AND EventKind = N'pegasus_case_search'
              AND ActorKind = N'Staff'
              AND ActorSubjectId = N'{subject}'
            """));

        var (_, secondChallenge) = Pkce();
        using var secondConsent = await browser.GetAsync(ConnectorAuthorizeUrl(secondChallenge, "automation.cases"));
        var secondHtml = await secondConsent.Content.ReadAsStringAsync();
        using var deny = await browser.PostAsync(AuthorizeHandlerUrl("Deny"), ConsentForm(secondHtml));
        Assert.Equal(HttpStatusCode.Redirect, deny.StatusCode);
        var callback = ParseQuery(deny.Headers.Location!);
        Assert.Equal("access_denied", callback["error"]);
        Assert.Equal("The connection was refused.", callback["error_description"]);
        Assert.False(callback.ContainsKey("code"));

        foreach (var eventKind in new[] { "automation_connector_authorized", "automation_connector_denied" })
        {
            Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"""
                SELECT COUNT(*) FROM ActionHistory
                WHERE EventKind = N'{eventKind}'
                  AND ActorKind = N'Staff'
                  AND ActorSubjectId = N'{subject}'
                """));
        }
    }

    [Fact]
    public async Task AnAccountWithNoStaffRoleCannotConsentForTheAutomationClient()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            localIntakeEnabled: true,
            TimeProvider.System,
            useIntegrationTestAuthentication: true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        var (_, challenge) = Pkce();

        // The Administrator's own page supplies the form the roleless account posts.
        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
        var html = await consent.Content.ReadAsStringAsync();
        Assert.True(consent.StatusCode == HttpStatusCode.OK, $"{(int)consent.StatusCode}: {html}");

        using (var pageRequest = new HttpRequestMessage(HttpMethod.Get, ConnectorAuthorizeUrl(challenge, "automation.cases")))
        {
            pageRequest.Headers.Add("X-Test-Roleless", "1");
            using var page = await browser.SendAsync(pageRequest);
            Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
            Assert.DoesNotContain(
                "Authorise the connector",
                await page.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        foreach (var handler in new[] { "Accept", "Deny" })
        {
            using var decision = new HttpRequestMessage(HttpMethod.Post, AuthorizeHandlerUrl(handler))
            {
                Content = ConsentForm(html)
            };
            decision.Headers.Add("X-Test-Roleless", "1");
            using var refused = await browser.SendAsync(decision);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE EventKind IN (N'automation_connector_authorized', N'automation_connector_denied')
            """));
    }

    [Theory]
    [InlineData(StaffRoleNames.Administrator)]
    [InlineData(StaffRoleNames.User)]
    public async Task DisabledClientCannotAuthoriseOrExchange(string role)
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            localIntakeEnabled: true,
            TimeProvider.System,
            useIntegrationTestAuthentication: true);
        using var mcpFactory = WithAutomationMcp(factory);
        using var browser = CreateBrowser(mcpFactory);
        using var connector = CreateConnector(mcpFactory);
        browser.DefaultRequestHeaders.Add("X-Test-Roles", role);
        var (verifier, challenge) = Pkce();

        using var consent = await browser.GetAsync(ConnectorAuthorizeUrl(challenge, "automation.cases"));
        var html = await consent.Content.ReadAsStringAsync();
        using var approve = await browser.PostAsync(AuthorizeHandlerUrl("Accept"), ConsentForm(html));
        var code = ParseQuery(approve.Headers.Location!)["code"]!;

        using (var scope = mcpFactory.Services.CreateScope())
        {
            var registry = scope.ServiceProvider.GetRequiredService<AutomationClientRegistry>();
            await registry.SetEnabledAsync(
                enabled: false,
                ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                "Integration-test kill switch",
                Guid.NewGuid().ToString("N"),
                CancellationToken.None);
        }

        // The disabled registration refuses the code exchange...
        using var exchange = await connector.PostAsync(
            AutomationMcp.TokenEndpointPath,
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = ConnectorRedirectUri,
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret
            }));
        Assert.False(exchange.IsSuccessStatusCode);

        // ...and a fresh authorization request never reaches the consent form.
        var (_, challenge2) = Pkce();
        using var refused = await browser.GetAsync(ConnectorAuthorizeUrl(challenge2, "automation.cases"));
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Authorise the connector", refusedBody, StringComparison.Ordinal);
    }

    private static WebApplicationFactory<Program> WithPersistentOAuthCredentials(
        IntakeWebApplicationFactory factory,
        X509Certificate2 signing,
        X509Certificate2 encryption) => WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.PostConfigure<OpenIddictServerOptions>(options =>
                {
                    options.SigningCredentials.Clear();
                    options.EncryptionCredentials.Clear();
                    options.SigningCredentials.Add(new(
                        new X509SecurityKey(signing),
                        SecurityAlgorithms.RsaSha256));
                    options.EncryptionCredentials.Add(new(
                        new X509SecurityKey(encryption),
                        SecurityAlgorithms.RsaOAEP,
                        SecurityAlgorithms.Aes256CbcHmacSha512));
                })));

    private static X509Certificate2 Certificate(
        string name,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            $"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(notBefore, notAfter);
        return X509CertificateLoader.LoadPkcs12(
            generated.Export(X509ContentType.Pkcs12),
            null,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient connector, string refreshToken, string? resource)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = ClientId,
            ["client_secret"] = ClientSecret
        };
        if (resource is not null)
        {
            form["resource"] = resource;
        }

        return connector.PostAsync(AutomationMcp.TokenEndpointPath, new FormUrlEncodedContent(form));
    }

    private static string AuthorizeHandlerUrl(string handler) =>
        AutomationMcp.AuthorizationEndpointPath + "?handler=" + handler;
}
