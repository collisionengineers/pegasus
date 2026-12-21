using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.IntegrationTests.Reports;

namespace Pegasus.IntegrationTests;

/// <summary>
/// End-to-end HTTP and SQL coverage for the Principal API Case read routes:
/// feature gating, bearer-only authentication, paused/revoked credentials,
/// 405 methods, identical 404s, eligibility, primary claim/registration facts,
/// frozen snapshot figures, observed and declared sends, undo, re-send, paired
/// works, since filtering, keyset paging and query-string validation.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalApiCaseReadTests
{
    private const string CasesPath = "/api/principal/v1/cases";
    private const string SubmissionsPath = "/api/principal/v1/submissions";

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly ActionActor Administrator = ActionActor.Staff(
        Guid.Parse("0f149cac-e1d4-4a57-925f-7c35d33d7f5b"),
        [StaffRole.Administrator]);

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static WebApplicationFactory<Program> WithPrincipalApi(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder => builder.UseSetting("Features:PrincipalApi", "true"));

    [Fact]
    public async Task ValidRepairableReportReadsFiguresWithoutOpeningSnapshotJson()
    {
        var commands = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, useIntegrationTestAuthentication: true, commandInterceptor: commands);
        using var api = WithPrincipalApi(factory);
        using var client = AnonymousClient(api);
        var secret = await IssueQdosCredentialAsync(api);
        var (principalId, lineageId) = await QdosPrincipalAsync(api.Services);
        var caseId = await SeedCaseAsync(api.Services, principalId, lineageId, 1, "QDOS26991-p", CaseTypeCodes.Inspection, BaseTime);
        var generationId = await SeedGenerationAsync(api.Services, caseId, caseId, BaseTime.AddHours(1),
            RepairableSnapshotJson(caseId, "QDOS26991-p", 100m, 50m, 25m, 200m, 25m, 400m, 80m, 480m));
        await SeedObservedSendAsync(api.Services, generationId, BaseTime.AddHours(2), BaseTime.AddHours(2));
        commands.Reset();

        using var response = await SendAsync(client, HttpMethod.Get, CasesPath, secret);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = Assert.Single((await ReadJsonAsync(response)).GetProperty("items").EnumerateArray());
        Assert.Single(item.GetProperty("reports").EnumerateArray());
        Assert.Equal(1, commands.CountContaining("[CaseReportGenerations]", "[FrozenIsJson]"));
        Assert.Equal(0, commands.CountMentioning("[SnapshotJson]"));
    }

    [Fact]
    public async Task MalformedFrozenSnapshotStillFaultsTheCaseRead()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        var (principalId, lineageId) = await QdosPrincipalAsync(api.Services);
        var caseId = await SeedCaseAsync(api.Services, principalId, lineageId, 1, "QDOS26992-p", CaseTypeCodes.Inspection, BaseTime);
        var generationId = await SeedGenerationAsync(api.Services, caseId, caseId, BaseTime.AddHours(1), "{broken");
        await SeedObservedSendAsync(api.Services, generationId, BaseTime.AddHours(2), BaseTime.AddHours(2));
        await using var scope = api.Services.CreateAsyncScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var store = new EfPrincipalCaseReadStore(contexts);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.ListAsync(principalId, null, null, 10, CancellationToken.None));
    }

    [Fact]
    public async Task SurfaceOffAuthenticationMethodsTrailingSlashAndIdentical404Responses()
    {
        // Feature off: both Case routes answer 404 problem documents even for
        // an anonymous caller, never a staff sign-in redirect.
        using (var offFactory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true))
        using (var offClient = AnonymousClient(offFactory))
        {
            using (var staffPage = await offClient.GetAsync("/Cases"))
            {
                Assert.Equal(HttpStatusCode.Redirect, staffPage.StatusCode);
            }

            using (var listOff = await offClient.GetAsync(CasesPath))
            {
                await AssertProblemAsync(listOff, HttpStatusCode.NotFound);
            }

            using (var detailOff = await offClient.GetAsync($"{CasesPath}/QDOS26001-p"))
            {
                await AssertProblemAsync(detailOff, HttpStatusCode.NotFound);
            }
        }

        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        using var anonymousClient = AnonymousClient(api);
        using var staffClient = IntakeWebDriver.CreateClient(api);
        var qdosSecret = await IssueQdosCredentialAsync(api);
        var (otherPrincipalId, otherLineageId, _) = await CreateOtherPrincipalAndCredentialAsync(api);
        var (qdosPrincipalId, qdosLineageId) = await QdosPrincipalAsync(api.Services);

        await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 1, "QDOS26001-p", CaseTypeCodes.Inspection, BaseTime);
        await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 2, "t.QDOS26002-p", CaseTypeCodes.Triage, BaseTime.AddMinutes(1), workflowState: null);
        await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 3, "QDOS26003-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(2), workflowState: nameof(CaseLifecycleState.CreatedInError), closureOutcome: nameof(CaseClosureOutcome.CreatedInError));
        await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 4, "QDOS26004-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(3), workflowState: nameof(CaseLifecycleState.SourceEmailUnlinked), closureOutcome: nameof(CaseClosureOutcome.SourceEmailUnlinked));
        await SeedCaseAsync(api.Services, otherPrincipalId, otherLineageId, 1, "OTHER26001-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(4));

        // No credential: 401 with Bearer challenge on both routes.
        using (var noCredList = await anonymousClient.GetAsync(CasesPath))
        {
            await AssertProblemAsync(noCredList, HttpStatusCode.Unauthorized);
            Assert.Contains("pegasus-principal-api", noCredList.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }

        using (var noCredDetail = await anonymousClient.GetAsync($"{CasesPath}/QDOS26001-p"))
        {
            await AssertProblemAsync(noCredDetail, HttpStatusCode.Unauthorized);
            Assert.Contains("pegasus-principal-api", noCredDetail.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        }

        // Staff authentication alone: reaches /Cases (200), refused 401 on Principal API.
        using (var staffCasesPage = await staffClient.GetAsync("/Cases"))
        {
            Assert.Equal(HttpStatusCode.OK, staffCasesPage.StatusCode);
        }

        using (var staffList = await staffClient.GetAsync(CasesPath))
        {
            await AssertProblemAsync(staffList, HttpStatusCode.Unauthorized);
        }

        using (var staffDetail = await staffClient.GetAsync($"{CasesPath}/QDOS26001-p"))
        {
            await AssertProblemAsync(staffDetail, HttpStatusCode.Unauthorized);
        }

        // Wrong methods: 405 with explicit Allow headers on Cases and Submissions.
        using (var postCases = await anonymousClient.PostAsync(CasesPath, new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(postCases, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", postCases.Content.Headers.Allow);
        }

        using (var postCasesSlash = await anonymousClient.PostAsync($"{CasesPath}/", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(postCasesSlash, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", postCasesSlash.Content.Headers.Allow);
        }

        using (var deleteCase = await SendAsync(anonymousClient, HttpMethod.Delete, $"{CasesPath}/QDOS26001-p", qdosSecret))
        {
            await AssertProblemAsync(deleteCase, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", deleteCase.Content.Headers.Allow);
        }

        using (var getSubmissions = await anonymousClient.GetAsync(SubmissionsPath))
        {
            await AssertProblemAsync(getSubmissions, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("POST", getSubmissions.Content.Headers.Allow);
        }

        using (var putSubmission = await anonymousClient.PutAsync($"{SubmissionsPath}/{Guid.NewGuid():D}", new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            await AssertProblemAsync(putSubmission, HttpStatusCode.MethodNotAllowed);
            Assert.Contains("GET", putSubmission.Content.Headers.Allow);
        }

        // Trailing slash serves the list identically to /cases.
        using (var listNoSlash = await SendAsync(anonymousClient, HttpMethod.Get, CasesPath, qdosSecret))
        using (var listWithSlash = await SendAsync(anonymousClient, HttpMethod.Get, $"{CasesPath}/", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, listNoSlash.StatusCode);
            Assert.Equal(HttpStatusCode.OK, listWithSlash.StatusCode);
            Assert.Equal(
                await listNoSlash.Content.ReadAsStringAsync(),
                await listWithSlash.Content.ReadAsStringAsync());
        }

        // Byte-identical 404 body and application-set headers (excluding Date) for
        // unknown, 44-char segment, foreign Principal, Triage, CreatedInError and SourceEmailUnlinked.
        var unknown404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/QDOS26999-p", qdosSecret);
        var tooLong404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/{new string('A', 44)}", qdosSecret);
        var foreign404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/OTHER26001-p", qdosSecret);
        var triage404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/t.QDOS26002-p", qdosSecret);
        var error404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/QDOS26003-p", qdosSecret);
        var unlinked404 = await ReadNotFoundSnapshotAsync(anonymousClient, $"{CasesPath}/QDOS26004-p", qdosSecret);

        AssertSameNotFound(unknown404, tooLong404);
        AssertSameNotFound(unknown404, foreign404);
        AssertSameNotFound(unknown404, triage404);
        AssertSameNotFound(unknown404, error404);
        AssertSameNotFound(unknown404, unlinked404);

        // Paused credential still reads both list and detail.
        await PauseQdosCredentialAsync(api);
        using (var pausedList = await SendAsync(anonymousClient, HttpMethod.Get, CasesPath, qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, pausedList.StatusCode);
        }

        using (var pausedDetail = await SendAsync(anonymousClient, HttpMethod.Get, $"{CasesPath}/QDOS26001-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, pausedDetail.StatusCode);
        }

        // Revoked credential is refused 401 on both routes.
        await RevokeQdosCredentialAsync(api);
        using (var revokedList = await SendAsync(anonymousClient, HttpMethod.Get, CasesPath, qdosSecret))
        {
            await AssertProblemAsync(revokedList, HttpStatusCode.Unauthorized);
        }

        using (var revokedDetail = await SendAsync(anonymousClient, HttpMethod.Get, $"{CasesPath}/QDOS26001-p", qdosSecret))
        {
            await AssertProblemAsync(revokedDetail, HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task EligibilityPrimaryFactsClosedOutcomesAndCaseInsensitiveReferenceMatching()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        using var client = AnonymousClient(api);
        var qdosSecret = await IssueQdosCredentialAsync(api);
        var (otherPrincipalId, otherLineageId, _) = await CreateOtherPrincipalAndCredentialAsync(api);
        var (qdosPrincipalId, qdosLineageId) = await QdosPrincipalAsync(api.Services);

        var openCaseId = await SeedCaseAsync(
            api.Services, qdosPrincipalId, qdosLineageId, 1, "QDOS26101-p", CaseTypeCodes.Inspection, BaseTime);
        await SeedPrimaryFactsAsync(
            api.Services,
            openCaseId,
            BaseTime,
            factClaimNumber: "OLD-CLAIM",
            confirmedClaimNumber: "NEW-CLAIM-42",
            factRegistration: "AB12CDE",
            confirmedRegistration: string.Empty);

        var suggestionOnlyCaseId = await SeedCaseAsync(
            api.Services, qdosPrincipalId, qdosLineageId, 2, "QDOS26102-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(1));
        await SeedPrimaryFactsAsync(
            api.Services,
            suggestionOnlyCaseId,
            BaseTime.AddMinutes(1),
            suggestionClaimNumber: "GUESS-99",
            suggestionRegistration: "ZZ99ZZZ");

        _ = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            3,
            "QDOS26103-p",
            CaseTypeCodes.Inspection,
            BaseTime.AddMinutes(2),
            workflowState: nameof(CaseLifecycleState.PrincipalCancelled),
            closureOutcome: nameof(CaseClosureOutcome.PrincipalCancelled));

        _ = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            4,
            "a.QDOS26104-p",
            CaseTypeCodes.Audit,
            BaseTime.AddMinutes(3),
            workflowState: nameof(CaseLifecycleState.CollisionEngineersRejected),
            closureOutcome: nameof(CaseClosureOutcome.CollisionEngineersRejected));

        // Paired Inspection + Audit (AuditReference a.QDOS26105-p) and paired standalone Audit (ap.QDOS26106-p).
        _ = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            5,
            "QDOS26105-p",
            CaseTypeCodes.InspectionAndAudit,
            BaseTime.AddMinutes(4),
            auditReference: "a.QDOS26105-p");

        _ = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            6,
            "a.QDOS26106-p",
            CaseTypeCodes.Audit,
            BaseTime.AddMinutes(5),
            auditReference: "ap.QDOS26106-p");

        // Excluded rows that must never appear in the list.
        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 7, "t.QDOS26107-p", CaseTypeCodes.Triage, BaseTime.AddMinutes(6), workflowState: null);
        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 8, "QDOS26108-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(7), workflowState: nameof(CaseLifecycleState.CreatedInError), closureOutcome: nameof(CaseClosureOutcome.CreatedInError));
        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 9, "QDOS26109-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(8), workflowState: nameof(CaseLifecycleState.SourceEmailUnlinked), closureOutcome: nameof(CaseClosureOutcome.SourceEmailUnlinked));
        _ = await SeedCaseAsync(api.Services, otherPrincipalId, otherLineageId, 1, "OTHER26101-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(9));

        using (var listResponse = await SendAsync(client, HttpMethod.Get, CasesPath, qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            var payload = await ReadJsonAsync(listResponse);
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("nextCursor").ValueKind);
            var items = payload.GetProperty("items");
            Assert.Equal(6, items.GetArrayLength());

            var first = items[0];
            Assert.Equal("QDOS26101-p", first.GetProperty("caseReference").GetString());
            Assert.Equal("inspection", first.GetProperty("caseType").GetString());
            Assert.Equal("NEW-CLAIM-42", first.GetProperty("claimNumber").GetString());
            Assert.Equal(JsonValueKind.Null, first.GetProperty("vehicleRegistration").ValueKind);
            Assert.Equal(JsonValueKind.Null, first.GetProperty("closed").ValueKind);

            var second = items[1];
            Assert.Equal("QDOS26102-p", second.GetProperty("caseReference").GetString());
            Assert.Equal(JsonValueKind.Null, second.GetProperty("claimNumber").ValueKind);
            Assert.Equal(JsonValueKind.Null, second.GetProperty("vehicleRegistration").ValueKind);

            Assert.Equal("principal-cancelled", items[2].GetProperty("closed").GetString());
            Assert.Equal("audit", items[3].GetProperty("caseType").GetString());
            Assert.Equal("collision-engineers-rejected", items[3].GetProperty("closed").GetString());
            Assert.Equal("auditreport", items[4].GetProperty("caseType").GetString());
            Assert.Equal("a.QDOS26106-p", items[5].GetProperty("caseReference").GetString());
        }

        // Case-insensitive lookup by dotted AuditReference (a. and ap.) returns stored Case/PO.
        using (var byAuditRef = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/a.qdos26105-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, byAuditRef.StatusCode);
            var item = await ReadJsonAsync(byAuditRef);
            Assert.Equal("QDOS26105-p", item.GetProperty("caseReference").GetString());
            Assert.Equal("auditreport", item.GetProperty("caseType").GetString());
        }

        using (var bySecondAuditRef = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/ap.qdos26106-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, bySecondAuditRef.StatusCode);
            var item = await ReadJsonAsync(bySecondAuditRef);
            Assert.Equal("a.QDOS26106-p", item.GetProperty("caseReference").GetString());
            Assert.Equal("audit", item.GetProperty("caseType").GetString());
        }
    }

    [Fact]
    public async Task ReportsServeLatestCountedSendFromFrozenSnapshotsIncludingDeclaredMarksUndoResendAndPairedWorks()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        using var client = AnonymousClient(api);
        var qdosSecret = await IssueQdosCredentialAsync(api);
        var (qdosPrincipalId, qdosLineageId) = await QdosPrincipalAsync(api.Services);

        // Case 1: unsent generation + sent initial report -> reports: [].
        var unsentCaseId = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 1, "QDOS26201-p", CaseTypeCodes.Inspection, BaseTime);
        var unsentGenId = await SeedGenerationAsync(api.Services, unsentCaseId, unsentCaseId, BaseTime.AddHours(1), RepairableSnapshotJson(unsentCaseId, "QDOS26201-p", 100m, 50m, 25m, 200m, 25m, 400m, 80m, 480m));
        var initialGenId = await SeedGenerationAsync(api.Services, unsentCaseId, unsentCaseId, BaseTime.AddHours(2), RepairableSnapshotJson(unsentCaseId, "QDOS26201-p", 100m, 50m, 25m, 200m, 25m, 400m, 80m, 480m), isInitial: true);
        Assert.NotEqual(Guid.Empty, unsentGenId);
        await SeedObservedSendAsync(api.Services, initialGenId, providerSentAtUtc: BaseTime.AddHours(2), observedSentAtUtc: BaseTime.AddHours(2));

        // Case 2: observed total-loss send with old ProviderSentAtUtc recorded now.
        var totalLossCaseId = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 2, "QDOS26202-p", CaseTypeCodes.Inspection, BaseTime);
        var totalLossGenId = await SeedGenerationAsync(
            api.Services,
            totalLossCaseId,
            totalLossCaseId,
            BaseTime.AddHours(1),
            TotalLossSnapshotJson(totalLossCaseId, "QDOS26202-p", 800m, 400m, 350m, 2400m, 150m, 4100m, 820m, 4920m, 6301.00m, "N", 630.10m));
        var oldProviderTime = BaseTime.AddHours(2);
        var recordedNow = BaseTime.AddDays(5);
        await SeedObservedSendAsync(api.Services, totalLossGenId, providerSentAtUtc: oldProviderTime, observedSentAtUtc: recordedNow);

        // Case 3: declared mark, then later send of a new Stale generation replaces figures.
        var resendCaseId = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 3, "QDOS26203-p", CaseTypeCodes.Inspection, BaseTime);
        var gen1Id = await SeedGenerationAsync(api.Services, resendCaseId, resendCaseId, BaseTime.AddHours(1), RepairableSnapshotJson(resendCaseId, "QDOS26203-p", 100m, 50m, 50m, 200m, 0m, 400m, 80m, 480m));
        var gen2Id = await SeedGenerationAsync(api.Services, resendCaseId, resendCaseId, BaseTime.AddHours(2), RepairableSnapshotJson(resendCaseId, "QDOS26203-p", 300m, 200m, 100m, 350m, 50m, 1000m, 200m, 1200m), state: "Stale");
        await SeedDeclaredSendAsync(api.Services, resendCaseId, gen1Id, markedAtUtc: BaseTime.AddHours(3));

        // Before the later send, the declared mark's figures are returned
        // with exact two-decimal money tokens in the JSON response.
        using (var declaredResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26203-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, declaredResponse.StatusCode);
            var item = await ReadJsonAsync(declaredResponse);
            var report = Assert.Single(item.GetProperty("reports").EnumerateArray());
            var costs = report.GetProperty("repairCosts");
            Assert.Equal("repairable", report.GetProperty("outcome").GetString());
            Assert.Equal("480.00", costs.GetProperty("gross").GetRawText());
            Assert.Equal("0.00", costs.GetProperty("additionalCosts").GetRawText());
            Assert.Equal(480.00m, costs.GetProperty("gross").GetDecimal());
            Assert.Equal(JsonValueKind.Null, report.GetProperty("totalLoss").ValueKind);
        }

        // Later send of the Stale generation replaces figures. Also tie another send at the
        // exact same instant with a SQL-higher / .NET-lower GUID so .NET ordering is proven over HTTP.
        var tieTime = BaseTime.AddHours(4);
        await SeedObservedSendAsync(
            api.Services,
            gen1Id,
            providerSentAtUtc: tieTime,
            observedSentAtUtc: tieTime,
            operationId: Guid.Parse("00000000-0000-0000-0000-000000000001"));
        await SeedObservedSendAsync(
            api.Services,
            gen2Id,
            providerSentAtUtc: tieTime,
            observedSentAtUtc: tieTime,
            operationId: Guid.Parse("00000001-0000-0000-0000-000000000000"));
        using (var resentResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26203-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, resentResponse.StatusCode);
            var item = await ReadJsonAsync(resentResponse);
            var report = Assert.Single(item.GetProperty("reports").EnumerateArray());
            Assert.Equal(500.00m, report.GetProperty("repairCosts").GetProperty("labour").GetDecimal());
            Assert.Equal(1200.00m, report.GetProperty("repairCosts").GetProperty("gross").GetDecimal());
        }

        // Case 4: declared mark then undo removes figures and moves lastActivityAtUtc.
        var undoCaseId = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 4, "QDOS26204-p", CaseTypeCodes.Inspection, BaseTime);
        var undoGenId = await SeedGenerationAsync(api.Services, undoCaseId, undoCaseId, BaseTime.AddHours(1), RepairableSnapshotJson(undoCaseId, "QDOS26204-p", 200m, 100m, 50m, 150m, 0m, 500m, 100m, 600m));
        var markId = await SeedDeclaredSendAsync(api.Services, undoCaseId, undoGenId, markedAtUtc: BaseTime.AddHours(2));
        using (var markedResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26204-p", qdosSecret))
        {
            var item = await ReadJsonAsync(markedResponse);
            Assert.Equal(1, item.GetProperty("reports").GetArrayLength());
        }

        var undoTime = BaseTime.AddDays(6);
        await UndoDeclaredSendAsync(api.Services, markId, undoTime);
        using (var undoneResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26204-p", qdosSecret))
        {
            var item = await ReadJsonAsync(undoneResponse);
            Assert.Equal(0, item.GetProperty("reports").GetArrayLength());
            Assert.Equal(undoTime, item.GetProperty("lastActivityAtUtc").GetDateTimeOffset());
        }

        // Case 5: Inspection + Audit with both works sent (inspection first, audit second),
        // then an Audit-work undo with no stage change moves lastActivityAtUtc and qualifies for since.
        var iaCaseId = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            5,
            "QDOS26205-p",
            CaseTypeCodes.InspectionAndAudit,
            BaseTime,
            auditReference: "a.QDOS26205-p");
        var iaAuditWorkId = await SeedAuditWorkAsync(api.Services, iaCaseId, BaseTime.AddHours(1));
        var iaPrimaryGen = await SeedGenerationAsync(
            api.Services, iaCaseId, iaCaseId, BaseTime.AddHours(1),
            TotalLossSnapshotJson(iaCaseId, "QDOS26205-p", 300m, 200m, 100m, 350m, 50m, 1000m, 200m, 1200m, 6301.00m, "N", 630.10m));
        var iaAuditGen = await SeedGenerationAsync(
            api.Services, iaCaseId, iaAuditWorkId, BaseTime.AddHours(2),
            TotalLossSnapshotJson(iaCaseId, "a.QDOS26205-p", 300m, 200m, 100m, 350m, 50m, 1000m, 200m, 1200m, 7461.00m, "N", 746.10m));
        await SeedObservedSendAsync(api.Services, iaPrimaryGen, providerSentAtUtc: BaseTime.AddHours(2), observedSentAtUtc: BaseTime.AddHours(2));
        var iaAuditMarkId = await SeedDeclaredSendAsync(api.Services, iaAuditWorkId, iaAuditGen, markedAtUtc: BaseTime.AddHours(3));

        using (var iaBoth = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26205-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, iaBoth.StatusCode);
            var item = await ReadJsonAsync(iaBoth);
            var reports = item.GetProperty("reports");
            Assert.Equal(2, reports.GetArrayLength());
            Assert.Equal("inspection", reports[0].GetProperty("kind").GetString());
            Assert.Equal("QDOS26205-p", reports[0].GetProperty("reference").GetString());
            Assert.Equal(5670.90m, reports[0].GetProperty("totalLoss").GetProperty("settlement").GetDecimal());
            Assert.Equal("audit", reports[1].GetProperty("kind").GetString());
            Assert.Equal("a.QDOS26205-p", reports[1].GetProperty("reference").GetString());
            Assert.Equal(6714.90m, reports[1].GetProperty("totalLoss").GetProperty("settlement").GetDecimal());
        }

        var auditUndoTime = BaseTime.AddDays(7);
        await UndoDeclaredSendAsync(api.Services, iaAuditMarkId, auditUndoTime);
        using (var sinceAuditUndo = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?since={Uri.EscapeDataString(auditUndoTime.ToString("O", CultureInfo.InvariantCulture))}", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, sinceAuditUndo.StatusCode);
            var items = (await ReadJsonAsync(sinceAuditUndo)).GetProperty("items");
            var only = Assert.Single(items.EnumerateArray());
            Assert.Equal("QDOS26205-p", only.GetProperty("caseReference").GetString());
            Assert.Equal(auditUndoTime, only.GetProperty("lastActivityAtUtc").GetDateTimeOffset());
            Assert.Equal(1, only.GetProperty("reports").GetArrayLength());
        }

        // Case 6: paired standalone Audit shows kinds "audit" and "second-audit",
        // and lookup by ap. returns the Case with its a. Case/PO.
        var pairedAuditCaseId = await SeedCaseAsync(
            api.Services,
            qdosPrincipalId,
            qdosLineageId,
            6,
            "a.QDOS26206-p",
            CaseTypeCodes.Audit,
            BaseTime,
            auditReference: "ap.QDOS26206-p");
        var secondAuditWorkId = await SeedAuditWorkAsync(api.Services, pairedAuditCaseId, BaseTime.AddHours(1));
        var firstAuditGen = await SeedGenerationAsync(
            api.Services, pairedAuditCaseId, pairedAuditCaseId, BaseTime.AddHours(1),
            RepairableSnapshotJson(pairedAuditCaseId, "a.QDOS26206-p", 200m, 100m, 50m, 150m, 0m, 500m, 100m, 600m));
        var secondAuditGen = await SeedGenerationAsync(
            api.Services, pairedAuditCaseId, secondAuditWorkId, BaseTime.AddHours(2),
            TotalLossSnapshotJson(pairedAuditCaseId, "ap.QDOS26206-p", 200m, 100m, 50m, 150m, 0m, 500m, 100m, 600m, 8000.00m, "S", 800.00m));
        await SeedObservedSendAsync(api.Services, firstAuditGen, providerSentAtUtc: BaseTime.AddHours(3), observedSentAtUtc: BaseTime.AddHours(3), secondGenerationId: secondAuditGen);

        using (var pairedAuditResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/ap.QDOS26206-p", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, pairedAuditResponse.StatusCode);
            var item = await ReadJsonAsync(pairedAuditResponse);
            Assert.Equal("a.QDOS26206-p", item.GetProperty("caseReference").GetString());
            Assert.Equal(BaseTime.AddHours(3), item.GetProperty("lastActivityAtUtc").GetDateTimeOffset());
            var reports = item.GetProperty("reports");
            Assert.Equal(2, reports.GetArrayLength());
            Assert.Equal("audit", reports[0].GetProperty("kind").GetString());
            Assert.Equal("a.QDOS26206-p", reports[0].GetProperty("reference").GetString());
            Assert.Equal("second-audit", reports[1].GetProperty("kind").GetString());
            Assert.Equal("ap.QDOS26206-p", reports[1].GetProperty("reference").GetString());
            Assert.Equal(7200.00m, reports[1].GetProperty("totalLoss").GetProperty("settlement").GetDecimal());
        }

        // Verify Case 1 has reports: [] and Case 2 qualifies for since=recordedNow
        // even though its ProviderSentAtUtc is older.
        using (var unsentResponse = await SendAsync(client, HttpMethod.Get, $"{CasesPath}/QDOS26201-p", qdosSecret))
        {
            var item = await ReadJsonAsync(unsentResponse);
            Assert.Equal(0, item.GetProperty("reports").GetArrayLength());
        }

        using (var sinceRecorded = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?since={Uri.EscapeDataString(recordedNow.ToString("O", CultureInfo.InvariantCulture))}", qdosSecret))
        {
            var items = (await ReadJsonAsync(sinceRecorded)).GetProperty("items");
            var refs = items.EnumerateArray().Select(item => item.GetProperty("caseReference").GetString()!).ToList();
            Assert.Contains("QDOS26202-p", refs);
            var totalLossItem = Assert.Single(items.EnumerateArray(), item => item.GetProperty("caseReference").GetString() == "QDOS26202-p");
            Assert.Equal(recordedNow, totalLossItem.GetProperty("lastActivityAtUtc").GetDateTimeOffset());
            var totalLossReport = Assert.Single(totalLossItem.GetProperty("reports").EnumerateArray());
            Assert.Equal(oldProviderTime, totalLossReport.GetProperty("sentAtUtc").GetDateTimeOffset());
            Assert.Equal(1200.00m, totalLossReport.GetProperty("repairCosts").GetProperty("labour").GetDecimal());
            Assert.Equal(5670.90m, totalLossReport.GetProperty("totalLoss").GetProperty("settlement").GetDecimal());
        }
    }

    [Fact]
    public async Task SinceFilterReopenPagingAcrossThreePagesAndQueryValidation()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var api = WithPrincipalApi(factory);
        using var client = AnonymousClient(api);
        var qdosSecret = await IssueQdosCredentialAsync(api);
        var (_, _, otherSecret) = await CreateOtherPrincipalAndCredentialAsync(api);
        var (qdosPrincipalId, qdosLineageId) = await QdosPrincipalAsync(api.Services);

        // Five Cases ordered by CreatedAtUtc, including a paired Case on page 1
        // whose two reports must stay together, and a reopened Case whose
        // StateEnteredAtUtc brings it into a later since window.
        var case1Id = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 1, "QDOS26301-p", CaseTypeCodes.Inspection, BaseTime);
        var case2Id = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 2, "QDOS26302-p", CaseTypeCodes.InspectionAndAudit, BaseTime.AddMinutes(1), auditReference: "a.QDOS26302-p");
        var case2AuditWork = await SeedAuditWorkAsync(api.Services, case2Id, BaseTime.AddMinutes(2));
        var gen2Primary = await SeedGenerationAsync(api.Services, case2Id, case2Id, BaseTime.AddMinutes(2), RepairableSnapshotJson(case2Id, "QDOS26302-p", 200m, 100m, 50m, 150m, 0m, 500m, 100m, 600m));
        var gen2Audit = await SeedGenerationAsync(api.Services, case2Id, case2AuditWork, BaseTime.AddMinutes(3), RepairableSnapshotJson(case2Id, "a.QDOS26302-p", 200m, 100m, 50m, 150m, 0m, 500m, 100m, 600m));
        await SeedObservedSendAsync(api.Services, gen2Primary, BaseTime.AddMinutes(3), BaseTime.AddMinutes(3));
        await SeedObservedSendAsync(api.Services, gen2Audit, BaseTime.AddMinutes(4), BaseTime.AddMinutes(4));

        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 3, "QDOS26303-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(2));
        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 4, "QDOS26304-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(3));
        _ = await SeedCaseAsync(api.Services, qdosPrincipalId, qdosLineageId, 5, "QDOS26305-p", CaseTypeCodes.Inspection, BaseTime.AddMinutes(4));

        // Close Case 1 then reopen it on 10 Dec 2026 09:30:00Z.
        var reopenAtUtc = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
        await using (var context = await api.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == case1Id);
            workflow.State = nameof(CaseLifecycleState.PrincipalCancelled);
            workflow.ClosureOutcome = nameof(CaseClosureOutcome.PrincipalCancelled);
            workflow.StateEnteredAtUtc = BaseTime.AddDays(1);
            await context.SaveChangesAsync();

            workflow.State = nameof(CaseLifecycleState.Review);
            workflow.ClosureOutcome = null;
            workflow.StateEnteredAtUtc = reopenAtUtc;
            await context.SaveChangesAsync();
        }

        // since with %2B positive offset (10:30+01:00 == 09:30Z) and calendar date includes reopened Case 1.
        using (var sinceOffset = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?since=2026-12-10T10:30:00%2B01:00", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, sinceOffset.StatusCode);
            var items = (await ReadJsonAsync(sinceOffset)).GetProperty("items");
            var reopened = Assert.Single(items.EnumerateArray());
            Assert.Equal("QDOS26301-p", reopened.GetProperty("caseReference").GetString());
            Assert.Equal(JsonValueKind.Null, reopened.GetProperty("closed").ValueKind);
            Assert.Equal(reopenAtUtc, reopened.GetProperty("lastActivityAtUtc").GetDateTimeOffset());
        }

        using (var sinceDate = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?since=2026-12-10", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, sinceDate.StatusCode);
            var items = (await ReadJsonAsync(sinceDate)).GetProperty("items");
            Assert.Single(items.EnumerateArray());
        }

        // More than seven fractional digits in since is truncated to seven digits and accepted.
        using (var sinceNanos = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?since=2026-12-10T09:29:00.123456789Z", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, sinceNanos.StatusCode);
            var items = (await ReadJsonAsync(sinceNanos)).GetProperty("items");
            var reopened = Assert.Single(items.EnumerateArray());
            Assert.Equal("QDOS26301-p", reopened.GetProperty("caseReference").GetString());
        }

        // Page across 3 pages (limit=2): 2 + 2 + 1 = 5 distinct Cases, no split reports.
        var collected = new List<string>();
        string? firstCursor;
        using (var page1Response = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?limit=2", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, page1Response.StatusCode);
            var page1 = await ReadJsonAsync(page1Response);
            var items = page1.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.Equal(2, items[1].GetProperty("reports").GetArrayLength());
            firstCursor = page1.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrWhiteSpace(firstCursor));
            collected.AddRange(items.EnumerateArray().Select(item => item.GetProperty("caseReference").GetString()!));
        }

        string? secondCursor;
        using (var page2Response = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?limit=2&cursor={Uri.EscapeDataString(firstCursor!)}", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, page2Response.StatusCode);
            var page2 = await ReadJsonAsync(page2Response);
            var items = page2.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            secondCursor = page2.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrWhiteSpace(secondCursor));
            collected.AddRange(items.EnumerateArray().Select(item => item.GetProperty("caseReference").GetString()!));
        }

        using (var page3Response = await SendAsync(client, HttpMethod.Get, $"{CasesPath}?limit=2&cursor={Uri.EscapeDataString(secondCursor!)}", qdosSecret))
        {
            Assert.Equal(HttpStatusCode.OK, page3Response.StatusCode);
            var page3 = await ReadJsonAsync(page3Response);
            var items = page3.GetProperty("items");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(JsonValueKind.Null, page3.GetProperty("nextCursor").ValueKind);
            collected.Add(items[0].GetProperty("caseReference").GetString()!);
        }

        Assert.Equal(5, collected.Count);
        Assert.Equal(5, collected.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("QDOS26301-p", collected[0]);
        Assert.Equal("QDOS26302-p", collected[1]);
        Assert.Equal("QDOS26303-p", collected[2]);
        Assert.Equal("QDOS26304-p", collected[3]);
        Assert.Equal("QDOS26305-p", collected[4]);

        // Cursor scope and query-string validation: every bad input is 400 with its field.
        var encodedCursor = Uri.EscapeDataString(firstCursor!);
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=2&cursor={encodedCursor}", otherSecret, "cursor");
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=2&since=2026-12-01&cursor={encodedCursor}", qdosSecret, "cursor");
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=3&cursor={encodedCursor}", qdosSecret, "cursor");
        await AssertValidationProblemAsync(client, $"{CasesPath}?cursor=not-a-valid-cursor", qdosSecret, "cursor");
        await AssertValidationProblemAsync(client, $"{CasesPath}?cursor=", qdosSecret, "cursor");
        const string expectedLimitTitle = "The page limit must be between 1 and 100.";
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=abc", qdosSecret, "limit", expectedLimitTitle);
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=", qdosSecret, "limit", expectedLimitTitle);
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=0", qdosSecret, "limit", expectedLimitTitle);
        await AssertValidationProblemAsync(client, $"{CasesPath}?limit=101", qdosSecret, "limit", expectedLimitTitle);
        await AssertValidationProblemAsync(client, $"{CasesPath}?since=", qdosSecret, "since");
        await AssertValidationProblemAsync(client, $"{CasesPath}?since=2026-12-01T09:30:00", qdosSecret, "since");
        await AssertValidationProblemAsync(client, $"{CasesPath}?since=not-a-date", qdosSecret, "since");
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string secret)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return await client.SendAsync(request);
    }

    private static HttpClient AnonymousClient(WebApplicationFactory<Program> factory)
    {
        var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        return client;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal((int)status, (await ReadJsonAsync(response)).GetProperty("status").GetInt32());
    }

    private static async Task AssertValidationProblemAsync(
        HttpClient client,
        string path,
        string secret,
        string expectedField,
        string? expectedTitle = null)
    {
        using var response = await SendAsync(client, HttpMethod.Get, path, secret);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await ReadJsonAsync(response);
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.Equal(expectedField, problem.GetProperty("field").GetString());
        if (expectedTitle is not null)
        {
            Assert.Equal(expectedTitle, problem.GetProperty("title").GetString());
        }
    }

    private static async Task<(string Body, string? ContentType, string[] Headers)> ReadNotFoundSnapshotAsync(
        HttpClient client,
        string path,
        string secret)
    {
        using var response = await SendAsync(client, HttpMethod.Get, path, secret);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var contentType = response.Content.Headers.ContentType?.ToString();
        var headers = response.Headers
            .Where(header => !string.Equals(header.Key, "Date", StringComparison.OrdinalIgnoreCase))
            .OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .Select(header => $"{header.Key}:{string.Join(",", header.Value)}")
            .ToArray();
        return (body, contentType, headers);
    }

    private static void AssertSameNotFound(
        (string Body, string? ContentType, string[] Headers) expected,
        (string Body, string? ContentType, string[] Headers) actual)
    {
        Assert.Equal(expected.Body, actual.Body);
        Assert.Equal(expected.ContentType, actual.ContentType);
        Assert.Equal(expected.Headers, actual.Headers);
    }

    private static async Task<(Guid PrincipalId, Guid LineageId)> QdosPrincipalAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var principal = await context.Principals.AsNoTracking()
            .Where(item => item.Code == QdosPrincipal.Code)
            .Select(item => new { item.Id, item.SequenceLineageId })
            .SingleAsync();
        return (principal.Id, principal.SequenceLineageId);
    }

    private static async Task<string> IssueQdosCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var (principalId, _) = await QdosPrincipalAsync(scope.ServiceProvider);
        var issued = await scope.ServiceProvider.GetRequiredService<IIssuePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                scope.ServiceProvider,
                principalId,
                0,
                $"issue:{Guid.NewGuid():N}",
                "principal case read test"),
            default);
        return issued.Secret ?? throw new InvalidOperationException("The issued secret was not returned.");
    }

    private static async Task PauseQdosCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var (principalId, _) = await QdosPrincipalAsync(scope.ServiceProvider);
        var current = await scope.ServiceProvider.GetRequiredService<IGetPrincipalCredential>()
            .ExecuteAsync(Administrator, principalId, default)
            ?? throw new InvalidOperationException("The credential was not issued.");
        await scope.ServiceProvider.GetRequiredService<IPausePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                scope.ServiceProvider,
                principalId,
                current.Version,
                $"pause:{Guid.NewGuid():N}",
                "principal case read test"),
            default);
    }

    private static async Task RevokeQdosCredentialAsync(WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var (principalId, _) = await QdosPrincipalAsync(scope.ServiceProvider);
        var current = await scope.ServiceProvider.GetRequiredService<IGetPrincipalCredential>()
            .ExecuteAsync(Administrator, principalId, default)
            ?? throw new InvalidOperationException("The credential was not issued.");
        await scope.ServiceProvider.GetRequiredService<IRevokePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                scope.ServiceProvider,
                principalId,
                current.Version,
                $"revoke:{Guid.NewGuid():N}",
                "principal case read test"),
            default);
    }

    private static async Task<(Guid PrincipalId, Guid LineageId, string Secret)> CreateOtherPrincipalAndCredentialAsync(
        WebApplicationFactory<Program> api)
    {
        await using var scope = api.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IContactDirectoryAdministration>().SaveAsync(
            new SaveContactRequest(
                Administrator, Guid.NewGuid(), 0, "Other Provider", null, null, null, null, true,
                ContactRole.Principal, "OTHER", CaseInspectionMode.PhysicalAddress, [],
                $"principal-case-read:other:{Guid.NewGuid():N}"),
            default);
        await using var context = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var principal = await context.Principals.AsNoTracking()
            .Where(item => item.Code == "OTHER" && item.IsActive)
            .Select(item => new { item.Id, item.SequenceLineageId })
            .SingleAsync();
        var issued = await services.GetRequiredService<IIssuePrincipalCredential>().ExecuteAsync(
            await CredentialRequestAsync(
                services,
                principal.Id,
                0,
                $"principal-case-read:issue-other:{Guid.NewGuid():N}",
                "principal case read test"),
            default);
        return (
            principal.Id,
            principal.SequenceLineageId,
            issued.Secret ?? throw new InvalidOperationException("The issued secret was not returned."));
    }

    private static async Task<PrincipalCredentialCommandRequest> CredentialRequestAsync(
        IServiceProvider services,
        Guid principalId,
        long expectedCredentialVersion,
        string operationKey,
        string reason)
    {
        var contextFactory = services.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var contact = await context.Principals.AsNoTracking()
            .Where(item => item.Id == principalId)
            .Select(item => new { ContactVersion = item.Organization.Version })
            .SingleAsync();
        return new(
            principalId,
            expectedCredentialVersion,
            Administrator,
            operationKey,
            reason,
            contact.ContactVersion);
    }

    private static async Task<Guid> SeedCaseAsync(
        IServiceProvider services,
        Guid principalId,
        Guid lineageId,
        int sequence,
        string reference,
        string type,
        DateTimeOffset createdAtUtc,
        string? auditReference = null,
        string? workflowState = nameof(CaseLifecycleState.Review),
        string? closureOutcome = null)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var caseId = Guid.NewGuid();
        context.Cases.Add(new CaseEntity
        {
            Id = caseId,
            PrincipalId = principalId,
            SequenceLineageId = lineageId,
            Year = 2026,
            Sequence = sequence,
            Reference = reference,
            AuditReference = auditReference,
            Type = type,
            InitialState = type == CaseTypeCodes.Triage ? null : "Review",
            CustodyState = "Confirmed",
            CreatedAtUtc = createdAtUtc,
            Version = 1,
            ConcurrencyToken = Guid.NewGuid()
        });
        if (workflowState is not null)
        {
            context.CaseWorkflows.Add(new CaseWorkflowEntity
            {
                CaseId = caseId,
                State = workflowState,
                StateEnteredAtUtc = createdAtUtc,
                ClosureOutcome = closureOutcome,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid()
            });
        }

        await context.SaveChangesAsync();
        return caseId;
    }

    private static async Task<Guid> SeedAuditWorkAsync(
        IServiceProvider services,
        Guid caseId,
        DateTimeOffset createdAtUtc)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var workId = Guid.NewGuid();
        context.CaseWorks.Add(new CaseWorkEntity
        {
            Id = workId,
            CaseId = caseId,
            Kind = CaseWorkKinds.Audit,
            CreatedAtUtc = createdAtUtc
        });
        await context.SaveChangesAsync();
        return workId;
    }

    private static async Task SeedPrimaryFactsAsync(
        IServiceProvider services,
        Guid caseId,
        DateTimeOffset atUtc,
        string? factClaimNumber = null,
        string? confirmedClaimNumber = null,
        string? suggestionClaimNumber = null,
        string? factRegistration = null,
        string? confirmedRegistration = null,
        string? suggestionRegistration = null)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var snapshot = new CaseDataSnapshotEntity
        {
            WorkId = caseId,
            CompletenessPolicyKey = "test-policy",
            CompletenessPolicyVersion = 1,
            CompletenessPolicySatisfied = true,
            AcceptedAtUtc = atUtc
        };
        context.CaseDataSnapshots.Add(snapshot);

        AddField(snapshot.Fields, caseId, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Fact, factClaimNumber, atUtc);
        AddField(snapshot.Fields, caseId, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Confirmed, confirmedClaimNumber, atUtc);
        AddField(snapshot.Fields, caseId, CaseDataFieldNames.ClaimNumber, CaseDataCodes.Suggestion, suggestionClaimNumber, atUtc);
        AddField(snapshot.Fields, caseId, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Fact, factRegistration, atUtc);
        AddField(snapshot.Fields, caseId, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Confirmed, confirmedRegistration, atUtc);
        AddField(snapshot.Fields, caseId, CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Suggestion, suggestionRegistration, atUtc);

        await context.SaveChangesAsync();

        static void AddField(
            List<CaseDataFieldEntity> fields,
            Guid workId,
            string fieldName,
            string valueKind,
            string? value,
            DateTimeOffset confirmedAtUtc)
        {
            if (value is null)
            {
                return;
            }

            var isConfirmed = valueKind == CaseDataCodes.Confirmed;
            fields.Add(new CaseDataFieldEntity
            {
                WorkId = workId,
                FieldName = fieldName,
                ValueKind = valueKind,
                ValueType = CaseDataCodes.Text,
                Value = value,
                SourceKind = isConfirmed ? CaseDataCodes.StaffCorrection : CaseDataCodes.IntakeEvidence,
                SourceIdentity = "test-source",
                SourceLabel = "test-label",
                PolicyKey = "test-policy",
                PolicyVersion = 1,
                ConfirmedByActor = isConfirmed ? "staff:test" : null,
                ConfirmedAtUtc = isConfirmed ? confirmedAtUtc : null
            });
        }
    }

    private static async Task<Guid> SeedGenerationAsync(
        IServiceProvider services,
        Guid caseId,
        Guid workId,
        DateTimeOffset generatedAtUtc,
        string snapshotJson,
        string state = "Generated",
        bool isInitial = false)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var id = Guid.NewGuid();
        context.Set<CaseReportGenerationEntity>().Add(new CaseReportGenerationEntity
        {
            Id = id,
            CaseId = caseId,
            WorkId = workId,
            CaseVersion = 1,
            SnapshotHash = $"{id:N}{id:N}",
            SnapshotJson = snapshotJson,
            TemplateVersion = "1",
            RendererVersion = "1",
            State = state,
            GeneratedAtUtc = generatedAtUtc,
            Version = 1,
            IsInitial = isInitial
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task SeedObservedSendAsync(
        IServiceProvider services,
        Guid generationId,
        DateTimeOffset providerSentAtUtc,
        DateTimeOffset observedSentAtUtc,
        Guid? operationId = null,
        Guid? secondGenerationId = null)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var id = operationId ?? Guid.NewGuid();
        context.Set<StaffMailSendOperationEntity>().Add(new StaffMailSendOperationEntity
        {
            Id = id,
            ActorKind = ActorKind.Staff,
            ActorSubjectId = Guid.NewGuid().ToString("D"),
            MailboxId = Guid.NewGuid(),
            MailboxGeneration = 1,
            OperationKey = $"send:{id:N}",
            PayloadHash = new string('7', 64),
            Purpose = StaffMailPurpose.CaseReport,
            ContextId = generationId,
            ContextVersion = 1,
            SecondContextId = secondGenerationId,
            SecondContextVersion = secondGenerationId.HasValue ? 1 : null,
            ComposeMode = StaffMailComposeMode.New,
            RecipientsJson = "[]",
            Subject = "report",
            Body = "report",
            AttachmentsJson = "[]",
            State = StaffMailState.Sent,
            CorrelationMarker = $"mail:{id:N}",
            CreatedAtUtc = providerSentAtUtc,
            RequestedAtUtc = providerSentAtUtc,
            ProviderSentAtUtc = providerSentAtUtc,
            ObservedSentAtUtc = observedSentAtUtc,
            Version = 1,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
    }

    private static async Task<Guid> SeedDeclaredSendAsync(
        IServiceProvider services,
        Guid workId,
        Guid generationId,
        DateTimeOffset markedAtUtc)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var id = Guid.NewGuid();
        context.CaseDeclaredReportSends.Add(new CaseDeclaredReportSendEntity
        {
            Id = id,
            WorkId = workId,
            GenerationId = generationId,
            Channel = nameof(ReportSendChannel.WhatsApp),
            MarkedAtUtc = markedAtUtc,
            MarkedByKind = "Staff",
            MarkedBySubjectId = Guid.NewGuid().ToString("D"),
            CreditedEngineerId = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task UndoDeclaredSendAsync(
        IServiceProvider services,
        Guid markId,
        DateTimeOffset undoneAtUtc)
    {
        await using var scope = services.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await contextFactory.CreateDbContextAsync();
        var mark = await context.CaseDeclaredReportSends.SingleAsync(item => item.Id == markId);
        mark.UndoneAtUtc = undoneAtUtc;
        await context.SaveChangesAsync();
    }

    private static string RepairableSnapshotJson(
        Guid caseId,
        string ourReference,
        decimal panelLabour,
        decimal paintLabour,
        decimal materials,
        decimal parts,
        decimal specialist,
        decimal net,
        decimal vat,
        decimal gross) =>
        BuildSnapshotJson(
            caseId,
            ourReference,
            AssessmentReportOutcome.Repairable,
            panelLabour,
            paintLabour,
            materials,
            parts,
            specialist,
            net,
            vat,
            gross,
            engineerValue: 5000.00m,
            salvageCategory: null,
            salvageValue: null);

    private static string TotalLossSnapshotJson(
        Guid caseId,
        string ourReference,
        decimal panelLabour,
        decimal paintLabour,
        decimal materials,
        decimal parts,
        decimal specialist,
        decimal net,
        decimal vat,
        decimal gross,
        decimal engineerValue,
        string salvageCategory,
        decimal salvageValue) =>
        BuildSnapshotJson(
            caseId,
            ourReference,
            AssessmentReportOutcome.TotalLoss,
            panelLabour,
            paintLabour,
            materials,
            parts,
            specialist,
            net,
            vat,
            gross,
            engineerValue,
            salvageCategory,
            salvageValue);

    private static string BuildSnapshotJson(
        Guid caseId,
        string ourReference,
        AssessmentReportOutcome outcome,
        decimal panelLabour,
        decimal paintLabour,
        decimal materials,
        decimal parts,
        decimal specialist,
        decimal net,
        decimal vat,
        decimal gross,
        decimal engineerValue,
        string? salvageCategory,
        decimal? salvageValue)
    {
        var input = AssessmentReportDraftWebTests.ReadyInput(caseId);
        var projected = AssessmentReportProjection.Project(input).Snapshot!;
        var estimate = input.CurrentEstimate!;
        var printed = new EstimatePrintedTotals(
            Parts: parts,
            PanelLabour: panelLabour,
            PaintLabour: paintLabour,
            Materials: materials,
            Specialist: specialist,
            Net: net,
            Vat: vat,
            Gross: gross);
        var costs = projected.Costs with
        {
            Totals = projected.Costs.Totals with { Printed = printed }
        };
        var report = projected with
        {
            OurReference = ourReference,
            Outcome = outcome,
            EngineerValue = engineerValue,
            SalvageCategory = salvageCategory,
            SalvageValue = salvageValue,
            Costs = costs,
            Photos = []
        };
        var snapshot = new CaseReportGenerationSnapshot(
            caseId,
            1,
            ourReference,
            $"gen:{Guid.NewGuid():N}",
            CaseReportActor.None,
            BaseTime,
            Guid.Empty,
            new string('0', 64),
            "image/png",
            estimate.SpecificationId,
            estimate.Version,
            costs,
            engineerValue,
            Guid.Empty,
            report.Content,
            report.Guides,
            report.ReportDate,
            report.AgreedFee,
            report.FeeDescriptionLines,
            [],
            [],
            report.PayloadVersion,
            "renderer/test",
            report)
        {
            CurrentEstimate = estimate
        };

        return JsonSerializer.Serialize(snapshot, SnapshotJsonOptions);
    }
}
