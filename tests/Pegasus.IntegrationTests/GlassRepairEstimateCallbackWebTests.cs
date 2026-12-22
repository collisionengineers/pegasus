using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Glass's repair estimate as an operator drives it — the
/// Estimate section's Launch and Resume, and the provider's own return at
/// <c>/Integrations/Glass/Callback/{correlation}</c> — through the real routes
/// and the host's own composition.
/// </summary>
/// <remarks>
/// <para>
/// Only the provider is replaced, and only by the one scripted Market Value
/// Assessor both Glass's suites share
/// (<see cref="GlassProviderFixture"/>), attached to the named client the
/// gateway resolves. Everything else is production wiring: the real session
/// store on LocalDB, the real Case edit lease, the real per-user credential
/// store, the host's own document custody, and the canonical import.
/// </para>
/// <para>
/// Nothing here is a real account, secret, provider address or vehicle: the
/// origins are reserved <c>.test</c> names, the credential is an obviously
/// synthetic fixture pair that never appears in an assertion message, and the
/// vehicle is the documented estate registration AB12CDE.
/// </para>
/// </remarks>
[Trait("Category", "SqlServer")]
public sealed class GlassRepairEstimateCallbackWebTests
{
    private const string PegasusOrigin = "https://localhost:7139/";
    internal const string CallbackRoute = "/Integrations/Glass/Callback/";
    internal const string OpeningRoute = "/Integrations/Glass/Opening/";
    internal const string VehicleRoute = "/Integrations/Glass/Vehicle/";
    private const string FixtureAccount = "glass-fixture-account";

    /// <summary>The Glass's login of a colleague whose connector runs a session: a made-up username.</summary>
    internal const string ColleagueAccount = "glass-colleague-fixture";

    private const string SecondColleagueAccount = "glass-second-colleague-fixture";
    private const string FixtureSecret = "glass-fixture-value-not-a-secret";

    /// <summary>A Glass's account key shaped like the one Stream A's store mints.</summary>
    private const string OtherAccountKey =
        "9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e0d9c8b7a6f5e4d3c2b1a0f9e8d";

    private static readonly DateTimeOffset FixedUtcNow = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    /// <summary>The export and its embedded calculation sheet, in a stable order.</summary>
    private static readonly string[] BothDocuments = ["application/pdf", "application/xml"];

    // ----------------------------------------------------------------- launch

    /// <summary>
    /// The session exists before the provider is touched, and the operator
    /// leaves for the estimator on the address the launch produced — which
    /// names Pegasus's own callback, not the provider's.
    /// </summary>
    [Fact]
    public async Task ALaunchSendsTheEngineerToTheEstimatorOnPegasusOwnCallback()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();

        using var launched = await workspace.LaunchAsync();

        var estimator = ReadEstimator(launched);
        Assert.Equal(GlassProviderFixture.EstimatorBase.Host, estimator.Host);
        var caller = new Uri(Query(estimator.Query)["caller"], UriKind.Absolute);
        Assert.Equal(new Uri(PegasusOrigin).Host, caller.Host);
        Assert.StartsWith(CallbackRoute, caller.AbsolutePath, StringComparison.Ordinal);

        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(workspace.CaseId, session.CaseId);
        Assert.Equal(DevelopmentOfflineIdentity.AdministratorId, session.PegasusUserId);
        Assert.Null(session.CallbackConsumedAtUtc);
        // The provider session never reaches the browser.
        Assert.DoesNotContain(
            GlassProviderFixture.EreSession, estimator.AbsoluteUri, StringComparison.Ordinal);
    }

    /// <summary>
    /// One operator action is one estimate: the second post of the same form
    /// gets the session the first created and starts nothing at the provider.
    /// </summary>
    [Fact]
    public async Task ADoubleClickOnLaunchGetsTheSessionTheFirstClickCreated()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var form = await workspace.LaunchFormAsync();

        using var first = await workspace.PostGlassAsync("LaunchGlass", form);
        using var second = await workspace.PostGlassAsync("LaunchGlass", form);

        Assert.Equal(ReadEstimator(first), ReadEstimator(second));
        Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(1, workspace.Mva.Count("POST /ere/start-ere"));
    }

    [Fact]
    public async Task TheRealCaseAuthorityRefusesAVersionNotReachedAndAnEndedLease()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var form = await workspace.LaunchFormAsync();
        var version = await workspace.CaseVersionAsync();
        var lease = form["editLeaseToken"];

        var facts = await workspace.RequireCaseAuthorityAsync(version, lease);

        Assert.Equal(GlassProviderFixture.Registration, facts.Registration);
        Assert.Equal(GlassProviderFixture.MileageMiles, facts.MileageMiles);
        // The Case has no Audit work: its current work is the primary work, whose id is the Case id.
        Assert.Equal(workspace.CaseId, facts.WorkId);
        await Assert.ThrowsAsync<CaseVersionConflictException>(() =>
            workspace.RequireCaseAuthorityAsync(version + 1, lease));

        await workspace.FinishEditingAsync();
        await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() =>
            workspace.RequireCaseAuthorityAsync(version, lease));
    }

    [Theory]
    [InlineData(CaseDataFieldNames.VehicleRegistration)]
    [InlineData(CaseDataFieldNames.VehicleMileage)]
    public async Task TheRealCaseAuthorityRefusesIncompleteVehicleFacts(string missingField)
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var form = await workspace.LaunchFormAsync();
        await workspace.RemoveCaseFieldAsync(missingField);
        var version = await workspace.CaseVersionAsync();

        await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(() =>
            workspace.RequireCaseAuthorityAsync(
                version,
                form["editLeaseToken"]));
    }

    [Fact]
    public async Task AnUnexpectedLaunchFaultSurfacesAndCreatesNoSession()
    {
        var fault = new GatewayFault
        {
            LaunchFailure = new InvalidOperationException("An unrelated failure inside the gateway.")
        };
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        await workspace.ClaimLeaseAsync();

        using var failed = await workspace.LaunchAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Empty(await workspace.SessionsAsync());
        Assert.Empty(workspace.Mva.Requests);
    }

    [Fact]
    public async Task AnExpectedLaunchRefusalReturnsToTheEstimateWithoutCreatingASession()
    {
        var fault = new GatewayFault
        {
            LaunchFailure = new GlassRepairEstimateRefusalException(
                "The case records no vehicle registration, so no Glass's estimate can be started for it.")
        };
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        await workspace.ClaimLeaseAsync();

        using var refused = await workspace.LaunchAsync();

        await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        Assert.Contains("no vehicle registration", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
        Assert.Empty(await workspace.SessionsAsync());
    }

    /// <summary>
    /// Issue 916: a Case that moved while the page was open (custody confirming
    /// a file bumps its version) or whose lease ended is answered as a refusal
    /// the operator can act on, never as a 500.
    /// </summary>
    [Theory]
    [InlineData("version")]
    [InlineData("lease-expired")]
    [InlineData("lease-held")]
    public async Task ACaseThatChangedRefusesTheLaunchWithAReloadAndRetryNotice(string change)
    {
        var caseId = Guid.NewGuid();
        var fault = new GatewayFault
        {
            LaunchFailure = change switch
            {
                "version" => new CaseVersionConflictException(caseId, expectedVersion: 1, actualVersion: 2),
                "lease-expired" => new CaseEditLeaseExpiredException(caseId, caseVersion: 2),
                _ => new CaseEditLeaseConflictException(caseId, caseVersion: 2),
            }
        };
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        await workspace.ClaimLeaseAsync();

        using var refused = await workspace.LaunchAsync();

        await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        Assert.Contains("The Case changed. Reload it and retry.", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
        Assert.Empty(await workspace.SessionsAsync());
    }

    /// <summary>
    /// Issue 916: Resume and Fetch again post the same handler, so a Case that
    /// moved or lost its lease is refused with the same reload notice there.
    /// </summary>
    [Theory]
    [InlineData("version")]
    [InlineData("lease-expired")]
    [InlineData("lease-held")]
    public async Task ACaseThatChangedRefusesTheResumeWithAReloadAndRetryNotice(string change)
    {
        var caseId = Guid.NewGuid();
        var fault = new GatewayFault();
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        workspace.Mva.Set("POST /ere/start-ere", new(HttpStatusCode.OK,
            GlassProviderFixture.StartEre(GlassProviderFixture.LaunchUrl().Replace(
                "&EuComp=1005_1005_powered_by_eucomp", string.Empty, StringComparison.Ordinal))));
        await workspace.ClaimLeaseAsync();
        using var launch = await workspace.LaunchAsync();
        var form = FormFor(await workspace.CaseHtmlAsync(), "LaunchGlass");
        fault.ResumeFailure = change switch
        {
            "version" => new CaseVersionConflictException(caseId, expectedVersion: 1, actualVersion: 2),
            "lease-expired" => new CaseEditLeaseExpiredException(caseId, caseVersion: 2),
            _ => new CaseEditLeaseConflictException(caseId, caseVersion: 2),
        };

        using var refused = await workspace.PostGlassAsync("LaunchGlass", form);

        await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        Assert.Contains("The Case changed. Reload it and retry.", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnHttp200ProviderRefusalReturnsToTheCaseAndRecordsNoEstimate()
    {
        await using var workspace = await Workspace.CreateAsync();
        workspace.Mva.Set(
            "POST /ere/start-ere",
            new Reply(
                HttpStatusCode.OK,
                "{\"message\":\"Profile not available\",\"status\":\"error\",\"ere_url\":\"\"}"));
        await workspace.ClaimLeaseAsync();

        using var refused = await workspace.LaunchAsync();

        await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, session.State);
        Assert.Equal(GlassFailure.StartStatus, session.FailureCode);
        Assert.Null(session.ProviderEstimateId);
        Assert.Empty(await workspace.EstimatesAsync());
        Assert.Empty(await workspace.RetainedMediaTypesAsync());
        Assert.Equal(1, workspace.Mva.Count("POST /ere/start-ere"));
        var html = WebUtility.HtmlDecode(await workspace.CaseHtmlAsync());
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.NotImported,
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.Imported,
            html,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Glass's is the one button (operator, 6 October 2026). While the staff
    /// member's session on the Case holds the account, a second click
    /// continues that session: its estimate is reopened, and no second
    /// session, vehicle or estimate is made.
    /// </summary>
    [Fact]
    public async Task ASecondGlassClickWhileTheSessionIsLiveContinuesItAndRecordsNoSecondSession()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var launchForm = await workspace.LaunchFormAsync();
        using (var first = await workspace.PostGlassAsync("LaunchGlass", launchForm))
        {
            _ = ReadEstimator(first);
        }
        var liveHtml = await workspace.CaseHtmlAsync();
        Assert.Contains("handler=LaunchGlass", liveHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-glass-slot=\"resume\"", liveHtml, StringComparison.Ordinal);

        var secondForm = new Dictionary<string, string>(launchForm, StringComparer.Ordinal)
        {
            ["operationKey"] = Guid.NewGuid().ToString("N"),
        };
        using var second = await workspace.PostGlassAsync("LaunchGlass", secondForm);

        _ = ReadEstimator(second);
        Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(2, workspace.Mva.Count("POST /ere/start-ere"));
    }

    [Fact]
    public async Task ASecondGlassClickContinuesAWaitingReturnWithoutANewSession()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        workspace.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.ServiceUnavailable, string.Empty));
        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }
        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.AwaitingGlass, waiting.State);
        await workspace.SeedOutsideSpecAsync();
        var html = await workspace.CaseHtmlAsync();
        Assert.DoesNotContain("data-glass-slot=\"ask\"", html, StringComparison.Ordinal);
        Assert.Contains("Waiting for Glass's", WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.Contains("Glass's has not sent the estimate yet. Pegasus tries again every 5 minutes for 2 hours.",
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        var vehicles = workspace.Mva.Count("GET /index/create-new-vehicle");
        var starts = workspace.Mva.Count("POST /ere/start-ere");
        var relays = workspace.Mva.Count("GET /ere/ere-callback/");

        using var again = await workspace.PostGlassAsync("LaunchGlass", FormFor(html, "LaunchGlass"));

        await AssertHandsBackToTheEstimateSectionAsync(again, workspace.CaseId);
        Assert.Equal(waiting.Id, Assert.Single(await workspace.SessionsAsync()).Id);
        Assert.Equal(vehicles, workspace.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(starts, workspace.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(relays, workspace.Mva.Count("GET /ere/ere-callback/"));
    }

    [Fact]
    public async Task ANewRetryPassReadsTheSavedWaitAndLandsItWithoutAPress()
    {
        var clock = new GlassRepairEstimateGatewayTests.TestClock(FixedUtcNow);
        await using var workspace = await Workspace.CreateAsync(clock: clock);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        workspace.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.ServiceUnavailable, string.Empty));
        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }
        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.AwaitingGlass, waiting.State);
        workspace.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.OK,
            "<a href=\"/ndp_download/export_1.xml\">Download</a>"));
        clock.Offset = TimeSpan.FromMinutes(5);
        var services = workspace.Services;
        using var pass = new Pegasus.Web.Background.GlassReturnRetryService(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<Pegasus.Web.Background.ProviderWorkQueue>(),
            services.GetRequiredService<GlassRepairEstimateAvailability>(),
            clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Pegasus.Web.Background.GlassReturnRetryService>.Instance);

        await pass.PassAsync(CancellationToken.None);
        using var result = await workspace.FollowAsync(OpeningRoute + waiting.Id);

        await AssertHandsBackToTheEstimateSectionAsync(result, workspace.CaseId);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, Assert.Single(await workspace.SessionsAsync()).State);
        Assert.Equal(1, workspace.Mva.Count("GET /ere/ere-callback/"));
        Assert.Single(await workspace.EstimatesAsync());
    }

    [Fact]
    public async Task ReplacingTheOwnersCredentialCancelsAWaitingReturn()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        workspace.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.ServiceUnavailable, string.Empty));
        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }
        Assert.Equal(GlassRepairEstimateSessionState.AwaitingGlass, Assert.Single(await workspace.SessionsAsync()).State);
        await using var scope = workspace.Services.CreateAsyncScope();
        var administrator = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var credentials = scope.ServiceProvider.GetRequiredService<IPerUserExternalCredentialAdministration>();
        var before = await credentials.GetAsync(administrator, DevelopmentOfflineIdentity.AdministratorId,
            ExternalCredentialProvider.GlassRepairEstimate, CancellationToken.None);
        var account = await scope.ServiceProvider.GetRequiredService<IGetStaffAccount>().ExecuteAsync(
            new(administrator, DevelopmentOfflineIdentity.AdministratorId), CancellationToken.None);
        Assert.NotNull(account);

        await credentials.ReplaceAsync(administrator, DevelopmentOfflineIdentity.AdministratorId,
            ExternalCredentialProvider.GlassRepairEstimate, before.Version, account.Account.Version,
            FixtureAccount, FixtureSecret, enabled: true, CancellationToken.None);

        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(await workspace.SessionsAsync()).State);
    }

    [Fact]
    public async Task AnUnknownSessionCanBeResumedOrExplicitlyClosedFromItsOwnersCasePage()
    {
        await using var workspace = await Workspace.CreateAsync();
        workspace.Mva.Set("POST /ere/start-ere", new(HttpStatusCode.OK,
            GlassProviderFixture.StartEre(GlassProviderFixture.LaunchUrl().Replace(
                "&EuComp=1005_1005_powered_by_eucomp", string.Empty, StringComparison.Ordinal))));
        await workspace.ClaimLeaseAsync();
        using var launch = await workspace.LaunchAsync();
        await AssertHandsBackToTheEstimateSectionAsync(launch, workspace.CaseId);
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, Assert.Single(await workspace.SessionsAsync()).State);
        var html = await workspace.CaseHtmlAsync();
        Assert.Contains("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.Contains("handler=CloseGlass", html, StringComparison.Ordinal);
        using var resumed = await workspace.PostGlassAsync("LaunchGlass", FormFor(html, "LaunchGlass"));
        await AssertHandsBackToTheEstimateSectionAsync(resumed, workspace.CaseId);
        // The start went unanswered on a vehicle the session recorded, so it
        // is asked again there; the answer is still unreadable.
        Assert.Equal(2, workspace.Mva.Count("POST /ere/start-ere"));
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));

        var close = FormFor(await workspace.CaseHtmlAsync(), "CloseGlass");
        close["reason"] = "Confirmed the calculation is closed in Glass's.";
        close["externalSessionClosed"] = "false";
        using var unconfirmed = await workspace.PostAsync("CloseGlass", close);
        Assert.Equal(HttpStatusCode.Found, unconfirmed.StatusCode);
        Assert.Equal(GlassRepairEstimateSessionState.Unknown, Assert.Single(await workspace.SessionsAsync()).State);
        close["externalSessionClosed"] = "true";
        using var closed = await workspace.PostAsync("CloseGlass", close);
        Assert.Equal(HttpStatusCode.Found, closed.StatusCode);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(await workspace.SessionsAsync()).State);
        Assert.DoesNotContain("handler=CloseGlass", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
        // Closing asks nothing more of the provider.
        Assert.Equal(2, workspace.Mva.Count("POST /ere/start-ere"));
    }

    /// <summary>
    /// The account has one live slot. While this Engineer holds it from
    /// another Case, this Case offers no launch and names that Case instead.
    /// </summary>
    [Fact]
    public async Task ALiveSessionOnAnotherCaseIsNamedHereAndNoLaunchIsOffered()
    {
        await using var workspace = await Workspace.CreateAsync();
        var otherCaseId = await workspace.SeedOwnSessionElsewhereAsync();

        var html = await workspace.CaseHtmlAsync();

        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ResumeGlass", html, StringComparison.Ordinal);
        Assert.Contains($"data-glass-elsewhere=\"{otherCaseId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("Open on", html, StringComparison.Ordinal);
        Assert.Contains($"/Cases/{otherCaseId:D}?section=estimate", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A session a colleague's connector runs shows on its Case with the
    /// existing line, naming them, and any member of staff who can open
    /// the assessment closes it with a reason. On another login, the
    /// staff member's own launch stays offered.
    /// </summary>
    [Fact]
    public async Task AConnectorsSessionShowsOnItsCaseAndStaffCloseItWithAReason()
    {
        await using var workspace = await Workspace.CreateAsync();
        var colleagueId = await workspace.SeedColleagueAsync("glass-colleague");
        var sessionId = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId, GlassAccountKey.Of(ColleagueAccount), pegasusUserId: colleagueId);
        await workspace.ClaimLeaseAsync();

        var html = await workspace.CaseHtmlAsync();

        Assert.Contains("data-glass-owner=\"connector\"", html, StringComparison.Ordinal);
        Assert.Contains(
            HtmlEncoder.Default.Encode(
                Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.ConnectorStarted("glass-colleague")),
            html,
            StringComparison.Ordinal);
        Assert.Contains(
            HtmlEncoder.Default.Encode(Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.ConnectorClosePrompt),
            html,
            StringComparison.Ordinal);
        Assert.Contains("handler=LaunchGlass", html, StringComparison.Ordinal);
        var close = FormFor(html, "CloseGlass");
        Assert.Equal(sessionId.ToString("D"), close["sessionId"]);

        close["reason"] = "The connector stopped part-way.";
        using (var closed = await workspace.PostAsync("CloseGlass", close))
        {
            Assert.Equal(HttpStatusCode.Found, closed.StatusCode);
        }

        var session = Assert.Single(await workspace.SessionsAsync(), item => item.Id == sessionId);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, session.State);
        Assert.Equal(ActorKind.Automation, session.OwnerKind);
        Assert.DoesNotContain("handler=CloseGlass", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Each person's connector has its own login, so two may be live on one
    /// Case. Neither is hidden behind the other or behind one that ended: a
    /// third person closes the one shown, then the next.
    /// </summary>
    [Fact]
    public async Task TwoColleaguesConnectorSessionsOnOneCaseAreEachShownAndClosed()
    {
        await using var workspace = await Workspace.CreateAsync();
        var firstColleague = await workspace.SeedColleagueAsync("glass-first");
        var secondColleague = await workspace.SeedColleagueAsync("glass-second");
        var older = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId, GlassAccountKey.Of(ColleagueAccount), pegasusUserId: firstColleague);
        var newer = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(SecondColleagueAccount),
            pegasusUserId: secondColleague,
            createdMinutesLater: 1);
        _ = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(SecondColleagueAccount),
            GlassRepairEstimateSessionState.Failed,
            secondColleague,
            createdMinutesLater: 2);
        await workspace.ClaimLeaseAsync();

        foreach (var (shown, person) in new[] { (newer, "glass-second"), (older, "glass-first") })
        {
            var html = await workspace.CaseHtmlAsync();
            Assert.Contains(
                HtmlEncoder.Default.Encode(
                    Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.ConnectorStarted(person)),
                html,
                StringComparison.Ordinal);
            var close = FormFor(html, "CloseGlass");
            Assert.Equal(shown.ToString("D"), close["sessionId"]);
            close["reason"] = "The connector stopped part-way.";
            using var closed = await workspace.PostAsync("CloseGlass", close);
            Assert.Equal(HttpStatusCode.Found, closed.StatusCode);
        }

        await using var scope = workspace.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionReader>();
        Assert.Equal(
            GlassRepairEstimateSessionState.Cancelled,
            (await reader.GetAutomationForCaseAsync(workspace.CaseId, firstColleague, CancellationToken.None))?.State);
        Assert.Null(await reader.FindLiveForAccountAsync(
            GlassAccountKey.Of(SecondColleagueAccount), CancellationToken.None));
    }

    /// <summary>
    /// The person whose connector holds their own login on the Case sees that
    /// session, and no launch, though a colleague's connector started later;
    /// a Close posted for the colleague's, which is not the one shown, stands.
    /// </summary>
    [Fact]
    public async Task APersonsOwnLiveConnectorSessionIsShownBeforeAColleaguesNewerOne()
    {
        await using var workspace = await Workspace.CreateAsync();
        var colleagueId = await workspace.SeedColleagueAsync("glass-colleague");
        var own = await workspace.SeedConnectorSessionAsync(workspace.CaseId, GlassAccountKey.Of(FixtureAccount));
        var colleagues = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(ColleagueAccount),
            pegasusUserId: colleagueId,
            createdMinutesLater: 1);
        await workspace.ClaimLeaseAsync();

        var html = await workspace.CaseHtmlAsync();

        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        var close = FormFor(html, "CloseGlass");
        Assert.Equal(own.ToString("D"), close["sessionId"]);

        close["sessionId"] = colleagues.ToString("D");
        close["reason"] = "The connector stopped part-way.";
        using (var closed = await workspace.PostAsync("CloseGlass", close))
        {
            Assert.Equal(HttpStatusCode.Found, closed.StatusCode);
        }

        var session = Assert.Single(await workspace.SessionsAsync(), item => item.Id == colleagues);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, session.State);
    }

    /// <summary>
    /// While the staff member's connector holds their own login, every other
    /// Case they open names the Case it is open on and offers no launch, and
    /// its own Case offers its line and no launch.
    /// </summary>
    [Fact]
    public async Task TheConnectorHoldingItsPersonsLoginIsNamedAndNoLaunchIsOffered()
    {
        await using var workspace = await Workspace.CreateAsync();
        var otherCaseId = await workspace.SeedOtherCaseAsync("GLAS31003");
        await workspace.SeedConnectorSessionAsync(otherCaseId, GlassAccountKey.Of(FixtureAccount));
        await workspace.ClaimLeaseAsync();

        var html = await workspace.CaseHtmlAsync();

        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.Contains($"data-glass-elsewhere=\"{otherCaseId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains(
            HtmlEncoder.Default.Encode(Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.HeldByConnector),
            html,
            StringComparison.Ordinal);
        Assert.Contains($"/Cases/{otherCaseId:D}?section=estimate", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConnectorHoldingItsPersonsLoginOnThisCaseShowsItsLineAndNoLaunch()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.SeedConnectorSessionAsync(workspace.CaseId, GlassAccountKey.Of(FixtureAccount));
        await workspace.ClaimLeaseAsync();

        var html = await workspace.CaseHtmlAsync();

        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.Contains("data-glass-owner=\"connector\"", html, StringComparison.Ordinal);
        Assert.Contains("handler=CloseGlass", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Case page with Glass's composed reads the session table at most
    /// twice whatever a connector holds: the Case's
    /// sessions, the viewer's and the connector's, in one statement, and who
    /// holds the login. A ceiling, not a total.
    /// </summary>
    [Fact]
    public async Task TheCasePageReadsTheSessionsAtMostTwiceWithAConnectorSessionHeldElsewhere()
    {
        var counter = new SqlStatementCounter();
        await using var workspace = await Workspace.CreateAsync(counter: counter);
        var otherCaseId = await workspace.SeedOtherCaseAsync("GLAS31003");
        await workspace.SeedConnectorSessionAsync(otherCaseId, GlassAccountKey.Of(FixtureAccount));
        await workspace.SeedConnectorSessionAsync(
            workspace.CaseId, GlassAccountKey.Of(ColleagueAccount), GlassRepairEstimateSessionState.Cancelled);
        _ = await workspace.CaseHtmlAsync();

        counter.Reset();
        var html = await workspace.CaseHtmlAsync();

        Assert.Contains($"data-glass-elsewhere=\"{otherCaseId:D}\"", html, StringComparison.Ordinal);
        var sessionReads = counter.CountMentioning("[GlassRepairEstimateSessions]");
        Assert.True(sessionReads <= 2, $"The page read the session table {sessionReads} times.");
        var credentialReads = counter.CountMentioning("[UserExternalCredentials]");
        Assert.True(credentialReads <= 1, $"The page read the credentials {credentialReads} times.");
    }

    /// <summary>
    /// An open session can be closed from its own Case by its owner, with
    /// the same confirmation as an uncertain one, and the account is then
    /// free for the next launch.
    /// </summary>
    [Fact]
    public async Task AnOpenSessionCanBeClosedFromItsCaseAndTheNextLaunchProceeds()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        using (var launched = await workspace.LaunchAsync())
        {
            _ = ReadEstimator(launched);
        }
        Assert.Equal(GlassRepairEstimateSessionState.Active, Assert.Single(await workspace.SessionsAsync()).State);
        var html = await workspace.CaseHtmlAsync();
        Assert.Contains("handler=CloseGlass", html, StringComparison.Ordinal);

        var close = FormFor(html, "CloseGlass");
        close["reason"] = "Closed in Glass's without saving.";
        close["externalSessionClosed"] = "true";
        using (var closed = await workspace.PostAsync("CloseGlass", close))
        {
            Assert.Equal(HttpStatusCode.Found, closed.StatusCode);
        }
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(await workspace.SessionsAsync()).State);

        using var next = await workspace.LaunchAsync();

        _ = ReadEstimator(next);
        Assert.Equal(2, (await workspace.SessionsAsync()).Count);
    }

    // --------------------------------------------------------------- the page

    /// <summary>
    /// The control belongs to the operator's own Glass's account. Without an
    /// enabled credential, the Estimate section offers nothing.
    /// </summary>
    [Fact]
    public async Task TheGlassControlIsAbsentWithoutAnEnabledAccount()
    {
        await using var workspace = await Workspace.CreateAsync(credentialed: false);

        var html = await workspace.CaseHtmlAsync();

        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ResumeGlass", html, StringComparison.Ordinal);
    }

    /// <summary>
    /// A host that does not reach Glass's offers no control even to an enabled
    /// account, and a launch posted at it regardless is refused with the
    /// Estimate section's notice rather than failing on a missing setting.
    /// </summary>
    [Fact]
    public async Task TheGlassControlIsAbsentAndALaunchIsRefusedWhereGlassIsNotComposed()
    {
        await using var workspace = await Workspace.CreateAsync(liveGlass: false);
        await workspace.ClaimLeaseAsync();

        var html = await workspace.CaseHtmlAsync();
        Assert.DoesNotContain("handler=LaunchGlass", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ResumeGlass", html, StringComparison.Ordinal);

        // No Glass's form is rendered, so the post borrows another form's
        // antiforgery token and lease, as a stale window would present them.
        var form = FormFor(html, "ReleaseLease");
        form["operationKey"] = Guid.NewGuid().ToString("N");
        form["expectedCaseVersion"] = (await workspace.CaseVersionAsync()).ToString(CultureInfo.InvariantCulture);
        using var refused = await workspace.PostAsync("LaunchGlass", form);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Empty(await workspace.SessionsAsync());
        Assert.Contains(
            HtmlEncoder.Default.Encode(Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.Unavailable),
            await workspace.CaseHtmlAsync(),
            StringComparison.Ordinal);
    }

    // ------------------------------------------------------------- the return

    /// <summary>
    /// The whole operator journey: Save &amp; Exit lands the calculation as the
    /// Case's repair spec in use, priced on the Standard labour-rate card,
    /// keeps both of the provider's documents, completes the session, and puts
    /// the operator back on the Estimate section.
    /// </summary>
    [Fact]
    public async Task TheProvidersReturnLandsTheSpecInUseKeepsBothDocumentsAndCompletesTheSession()
    {
        await using var workspace = await Workspace.CreateAsync(role: StaffRoleNames.User);
        var card = await workspace.SetStandardRateAsync(80m);
        await workspace.ClaimLeaseAsync();
        var launchVersion = await workspace.CaseVersionAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();

        using var returned = await workspace.ReturnAsync(correlation);

        await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Null(session.FailureCode);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, session.State);
        Assert.NotNull(session.CallbackConsumedAtUtc);

        var estimate = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, estimate.Source.Route);
        Assert.Equal(RepairSpecificationState.Draft, estimate.State);
        Assert.True(estimate.IsCurrent);
        Assert.Equal(new EstimateRateSnapshot(card.Id, card.Version, 80m), estimate.Details.Rate);
        Assert.Equal(80m, estimate.Details.HourlyRate);
        Assert.NotEmpty(estimate.Lines);
        Assert.Equal(BothDocuments, await workspace.RetainedMediaTypesAsync());
        // Only landing the Draft is a staff mutation; retaining its two source
        // artifacts must not spend the authority the import still needs.
        Assert.Equal(launchVersion + 1, await workspace.CaseVersionAsync());
    }

    /// <summary>
    /// The same repair spec is resumed (operator, 6 October 2026). Once a
    /// return has landed the spec, Glass's on it reopens the same estimate on
    /// the same stock vehicle, and the next Save &amp; Exit updates that spec
    /// in place: one vehicle at Glass's, one spec on the Case.
    /// </summary>
    [Fact]
    public async Task GlassOnTheReturnedSpecReopensItsEstimateAndTheNextReturnUpdatesThatSpec()
    {
        await using var workspace = await Workspace.CreateAsync(role: StaffRoleNames.User);
        await workspace.SetStandardRateAsync(80m);
        await workspace.ClaimLeaseAsync();
        using (var first = await workspace.ReturnAsync(await workspace.LaunchAndReadCorrelationAsync()))
        {
            await AssertHandsBackToTheEstimateSectionAsync(first, workspace.CaseId);
        }
        var spec = Assert.Single(await workspace.EstimatesAsync());
        if (!(await workspace.CaseHtmlAsync()).Contains("name=\"editLeaseToken\"", StringComparison.Ordinal))
        {
            await workspace.ClaimLeaseAsync();
        }

        Assert.Equal(spec.SpecificationId.ToString("D"), (await workspace.LaunchFormAsync())["estimate"]);
        var correlation = await workspace.LaunchAndReadCorrelationAsync();

        Assert.Equal(2, (await workspace.SessionsAsync()).Count);
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(2, workspace.Mva.Count("POST /ere/start-ere"));

        // The estimate saved again is a different document for the same vehicle.
        workspace.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml() + "\n",
            ContentType: "application/xml"));
        using var second = await workspace.ReturnAsync(correlation);

        await AssertHandsBackToTheEstimateSectionAsync(second, workspace.CaseId);
        Assert.All(
            await workspace.SessionsAsync(),
            session => Assert.Equal(GlassRepairEstimateSessionState.Completed, session.State));
        var updated = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(spec.SpecificationId, updated.SpecificationId);
        Assert.Equal(spec.Details.Name, updated.Details.Name);
        Assert.Equal(spec.Details.Rate, updated.Details.Rate);
        Assert.True(updated.IsCurrent);
        Assert.NotEqual(spec.Source.Sha256, updated.Source.Sha256);
        Assert.NotEmpty(updated.Lines);
    }

    [Fact]
    public async Task AfterCreateAuditAnInspectionCanReopenItsGlassEstimateAndOnlyItsOwnSpecChanges()
    {
        await using var workspace = await Workspace.CreateAsync(role: StaffRoleNames.Administrator);
        await workspace.SetStandardRateAsync(80m);
        var caseId = workspace.CaseId;
        var engineer = await workspace.SeedColleagueAsync("glass-paired-engineer");
        await using var scope = workspace.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        await db.CaseWorkflows.Where(row => row.CaseId == caseId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.AssignedEngineerId, engineer));
        await workspace.ClaimLeaseAsync();
        using (var first = await workspace.ReturnAsync(await workspace.LaunchAndReadCorrelationAsync()))
        {
            await AssertHandsBackToTheEstimateSectionAsync(first, caseId);
        }
        var original = Assert.Single(await workspace.EstimatesAsync());
        var lease = FormFor(await workspace.CaseHtmlAsync(), "ReleaseLease")["editLeaseToken"];
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var audit = await scope.ServiceProvider.GetRequiredService<ICreateAudit>().ExecuteAsync(
            new(caseId, await workspace.CaseVersionAsync(), actor, "create-with-glass", lease), default);
        var copy = Assert.Single(await workspace.EstimatesAsync());
        Assert.NotEqual(original.SpecificationId, copy.SpecificationId);
        Assert.Equal(original.Source.Sha256, copy.Source.Sha256);

        await workspace.ClaimLeaseAsync();
        var url = $"/Cases/{caseId:D}?section=estimate&view=inspection";
        var form = FormFor(await workspace.Client.GetStringAsync(url), "LaunchGlass");
        Assert.Equal("inspection", form["view"]);
        Assert.Equal(original.SpecificationId.ToString("D"), form["estimate"]);
        using var launched = await workspace.PostGlassAsync("LaunchGlass", form);
        var estimator = ReadEstimator(launched);
        var correlation = new Uri(Query(estimator.Query)["caller"], UriKind.Absolute).Segments[^1];
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));
        var auditHtml = await workspace.CaseHtmlAsync();
        Assert.DoesNotContain("handler=LaunchGlass", auditHtml, StringComparison.Ordinal);
        Assert.Contains("view=inspection", auditHtml, StringComparison.Ordinal);
        workspace.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, GlassEstimateXmlParserTests.GlassExport.BuildXml() + "\n", ContentType: "application/xml"));
        using var second = await workspace.ReturnAsync(correlation);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains($"data-glass-return=\"/Cases/{caseId:D}?section=estimate&view=inspection\"",
            WebUtility.HtmlDecode(await second.Content.ReadAsStringAsync()), StringComparison.Ordinal);

        var updated = Assert.Single(await workspace.EstimatesAsync(CaseWorkSelector.Primary));
        Assert.Equal(original.SpecificationId, updated.SpecificationId);
        Assert.NotEqual(original.Source.Sha256, updated.Source.Sha256);
        var unchanged = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(copy.SpecificationId, unchanged.SpecificationId);
        Assert.Equal(copy.Source.Sha256, unchanged.Source.Sha256);
        Assert.All(await workspace.SessionsAsync(), session => Assert.Equal(caseId, session.WorkId));
        var auditLaunch = await workspace.LaunchFormAsync();
        Assert.Equal(unchanged.SpecificationId.ToString("D"), auditLaunch["estimate"]);
        using var own = await workspace.PostGlassAsync("LaunchGlass", auditLaunch);
        _ = ReadEstimator(own);
        Assert.Equal(audit.AuditWorkId, Assert.Single(await workspace.SessionsAsync(),
            session => session.State == GlassRepairEstimateSessionState.Active).WorkId);
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));
    }

    /// <summary>
    /// Issue 916: a return whose export the reader refuses is kept on the Case
    /// as a rejected export, and the Estimate section offers to fetch the same
    /// estimate again beside a new launch. Fetching it after the export is
    /// readable lands the repair spec without a second vehicle or estimate.
    /// A legacy session-wide occurrence already retained before deployment is
    /// replayed as-is when the exact refused export is delivered.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadableExportReplaysLegacyCustodyOrKeepsARemovedArtifactRemoved(bool removeBeforeReturn)
    {
        await using var workspace = await Workspace.CreateAsync(role: StaffRoleNames.User);
        await workspace.SetStandardRateAsync(80m);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        var launch = Assert.Single(await workspace.SessionsAsync());
        const string rejectedXml = "<Estimation><GlobalSetting /></Estimation>";
        var rejectedBytes = Encoding.UTF8.GetBytes(rejectedXml);
        var rejectedSha256 = Convert.ToHexStringLower(SHA256.HashData(rejectedBytes));
        var rejectedOperationKey =
            $"{launch.OperationKey}:rejected-xml:{rejectedSha256[..16]}";
        var legacyOccurrenceIdentity = $"glass-estimate:{launch.Id:D}:rejected-xml";
        workspace.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK, rejectedXml, ContentType: "application/xml"));

        CaseArtifactCustodyResult original;
        await using (var scope = workspace.CreateScope())
        {
            original = await scope.ServiceProvider.GetRequiredService<ICaseArtifactCustody>().RetainAsync(
                new CaseArtifactCustodyRequest(
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    workspace.CaseId,
                    IntakeReceiptId: null,
                    OccurrenceIdentity: legacyOccurrenceIdentity,
                    OperationKey: rejectedOperationKey,
                    FileName: $"glass-estimate-{launch.ProviderEstimateId}-rejected.xml",
                    MediaType: "application/xml",
                    ContentLength: rejectedBytes.LongLength,
                    Sha256: rejectedSha256,
                    Content: new MemoryStream(rejectedBytes, writable: false),
                    SemanticRole: DocumentSemanticRole.CeEstimate,
                    SeriesIdentity: GlassRepairEstimateGateway.SeriesIdentity(
                        launch.ProviderEstimateId!, "rejected-xml")),
                CancellationToken.None);
        }

        if (removeBeforeReturn)
        {
            await using var scope = workspace.CreateScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var version = await context.Set<DocumentVersionEntity>()
                .SingleAsync(item => item.Id == original.VersionId);
            version.IsLogicallyRemoved = true;
            await context.SaveChangesAsync();
        }

        using var returned = await workspace.ReturnAsync(correlation);

        await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        var failed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.Equal("glass.export.unreadable", failed.FailureCode);
        Assert.Empty(await workspace.EstimatesAsync());
        if (!removeBeforeReturn)
        {
            Assert.Equal("application/xml", Assert.Single(await workspace.RetainedMediaTypesAsync()));
        }
        await using (var scope = workspace.CreateScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var retained = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join document in context.Set<CaseDocumentEntity>().AsNoTracking()
                    on occurrence.DocumentId equals document.Id
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == workspace.CaseId
                    && occurrence.OperationKey == rejectedOperationKey
                select new { Occurrence = occurrence, Document = document, Version = version })
                .SingleAsync();
            Assert.Equal(legacyOccurrenceIdentity, retained.Occurrence.SourceOccurrenceIdentity);
            Assert.Equal(original.DocumentId, retained.Document.Id);
            Assert.Equal(original.VersionId, retained.Version.Id);
            Assert.Equal(original.OccurrenceId, retained.Occurrence.Id);
            Assert.Equal(rejectedSha256, retained.Version.Sha256);
            Assert.Equal(removeBeforeReturn, retained.Version.IsLogicallyRemoved);

            var resultArtifacts = await context.Set<GlassRepairEstimateSessionEntity>()
                .Where(item => item.Id == launch.Id)
                .Select(item => item.ResultArtifactsJson)
                .SingleAsync();
            using var resultJson = JsonDocument.Parse(resultArtifacts!);
            if (removeBeforeReturn)
            {
                Assert.False(resultJson.RootElement.TryGetProperty("rejectedXml", out _));
            }
            else
            {
                var rejected = resultJson.RootElement.GetProperty("rejectedXml");
                Assert.Equal(original.DocumentId, rejected.GetProperty("documentId").GetGuid());
                Assert.Equal(original.VersionId, rejected.GetProperty("versionId").GetGuid());
                Assert.Equal(original.OccurrenceId, rejected.GetProperty("occurrenceId").GetGuid());
            }
        }
        var html = await workspace.CaseHtmlAsync();
        Assert.Contains("Fetch again", html, StringComparison.Ordinal);
        Assert.Contains("handler=LaunchGlass", html, StringComparison.Ordinal);

        workspace.Mva.Set("GET /ndp_download/", new(
            HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(),
            ContentType: "application/xml"));
        using var fetched = await workspace.PostGlassAsync("ResumeGlass", FormFor(html, "ResumeGlass"));

        await AssertHandsBackToTheEstimateSectionAsync(fetched, workspace.CaseId);
        var completed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(1, workspace.Mva.Count("GET /index/create-new-vehicle"));
        Assert.Equal(1, workspace.Mva.Count("POST /ere/start-ere"));
        Assert.DoesNotContain("Fetch again", await workspace.CaseHtmlAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RefusedPlaceholderSheetGenerationsAndExactReplayUseRealCaseCustody()
    {
        var logs = new CapturingLoggerProvider();
        await using var workspace = await Workspace.CreateAsync(logs: logs);
        await workspace.SetStandardRateAsync(80m);
        await workspace.ClaimLeaseAsync();
        GlassProviderFixture.ScriptUnknownPlate(workspace.Mva);
        workspace.Mva.Set("GET /ere/export-vehicle/", new(HttpStatusCode.OK, string.Empty));

        var sheetA = "%PDF-1.4\nrefused render A"u8.ToArray();
        var sheetB = "%PDF-1.4\nrefused render B"u8.ToArray();
        GlassProviderFixture.ScriptEstimator(workspace.Mva, sheetA);
        var correlation = await workspace.LaunchAndReadCorrelationAsync();

        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }

        var firstFailure = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, firstFailure.State);
        Assert.Equal("glass.export.unreadable", firstFailure.FailureCode);
        Assert.Empty(await workspace.EstimatesAsync());
        var html = await workspace.CaseHtmlAsync();
        Assert.Contains("Fetch again", html, StringComparison.Ordinal);

        GlassProviderFixture.ScriptEstimator(workspace.Mva, sheetB);
        using (var second = await workspace.PostGlassAsync("ResumeGlass", FormFor(html, "ResumeGlass")))
        {
            await AssertHandsBackToTheEstimateSectionAsync(second, workspace.CaseId);
        }

        var secondFailure = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, secondFailure.State);
        Assert.Equal("glass.export.unreadable", secondFailure.FailureCode);
        Assert.Empty(await workspace.EstimatesAsync());
        html = await workspace.CaseHtmlAsync();

        var generations = new List<(DocumentOccurrenceEntity Occurrence, CaseDocumentEntity Document, DocumentVersionEntity Version)>();
        await using (var scope = workspace.CreateScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var rows = await (
                from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join document in context.Set<CaseDocumentEntity>().AsNoTracking()
                    on occurrence.DocumentId equals document.Id
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.CaseId == workspace.CaseId
                    && occurrence.OperationKey.StartsWith($"{firstFailure.OperationKey}:rejected-pdf:")
                select new { Occurrence = occurrence, Document = document, Version = version })
                .ToListAsync();
            generations.AddRange(rows.Select(item => (item.Occurrence, item.Document, item.Version)));
        }

        Assert.Equal(2, generations.Count);
        var operationA = $"{firstFailure.OperationKey}:rejected-pdf:{Convert.ToHexStringLower(SHA256.HashData(sheetA))[..16]}";
        var operationB = $"{firstFailure.OperationKey}:rejected-pdf:{Convert.ToHexStringLower(SHA256.HashData(sheetB))[..16]}";
        var firstGeneration = Assert.Single(generations, item => item.Occurrence.OperationKey == operationA);
        var secondGeneration = Assert.Single(generations, item => item.Occurrence.OperationKey == operationB);
        Assert.Equal(GlassRepairEstimateGateway.SeriesIdentity(
            GlassProviderFixture.EreId, "rejected-pdf"), firstGeneration.Document.SeriesIdentity);
        Assert.Equal(firstGeneration.Document.SeriesIdentity, secondGeneration.Document.SeriesIdentity);
        Assert.NotEqual(firstGeneration.Document.Id, secondGeneration.Document.Id);
        Assert.NotEqual(firstGeneration.Version.Id, secondGeneration.Version.Id);
        Assert.NotEqual(firstGeneration.Occurrence.SourceOccurrenceIdentity,
            secondGeneration.Occurrence.SourceOccurrenceIdentity);
        Assert.Equal(
            GlassRepairEstimateGateway.RejectedPdfOccurrenceIdentity(
                firstFailure.Id, Convert.ToHexStringLower(SHA256.HashData(sheetA))),
            firstGeneration.Occurrence.SourceOccurrenceIdentity);
        Assert.Equal(
            GlassRepairEstimateGateway.RejectedPdfOccurrenceIdentity(
                firstFailure.Id, Convert.ToHexStringLower(SHA256.HashData(sheetB))),
            secondGeneration.Occurrence.SourceOccurrenceIdentity);
        using (var replay = await workspace.PostGlassAsync("ResumeGlass", FormFor(html, "ResumeGlass")))
        {
            await AssertHandsBackToTheEstimateSectionAsync(replay, workspace.CaseId);
        }

        var replayed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, replayed.State);
        Assert.Equal("glass.export.unreadable", replayed.FailureCode);
        Assert.Empty(await workspace.EstimatesAsync());
        await using (var scope = workspace.CreateScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.Equal(2, await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .CountAsync(item => item.CaseId == workspace.CaseId
                    && item.OperationKey.StartsWith($"{firstFailure.OperationKey}:rejected-pdf:")));
            var results = await context.Set<GlassRepairEstimateSessionEntity>()
                .Where(item => item.Id == firstFailure.Id)
                .Select(item => item.ResultArtifactsJson)
                .SingleAsync();
            using var json = JsonDocument.Parse(results!);
            var rejected = json.RootElement.GetProperty("rejectedPdf");
            Assert.Equal(secondGeneration.Document.Id, rejected.GetProperty("documentId").GetGuid());
            Assert.Equal(secondGeneration.Version.Id, rejected.GetProperty("versionId").GetGuid());
            Assert.Equal(secondGeneration.Occurrence.Id, rejected.GetProperty("occurrenceId").GetGuid());
        }
        Assert.DoesNotContain(logs.Entries, entry =>
            entry.Message.Contains("could not retain an export in custody", StringComparison.Ordinal));
        Assert.Equal(1, workspace.Mva.Count("POST /index/unqualified-vehicle-insert"));
    }

    /// <summary>
    /// The return is claimed at once and its import runs in the background:
    /// the window waits on the Glass's window, which says the estimate is being
    /// brought back. The same return again while the import runs waits on the
    /// same work and relays nothing a second time.
    /// </summary>
    [Fact]
    public async Task TheReturnWaitsOnItsBackgroundImportAndARepeatWaitsOnTheSameWork()
    {
        var importGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fault = new GatewayFault { ImportGate = importGate };
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();

        using var returned = await workspace.Client.GetAsync(
            CallbackRoute + correlation + GlassProviderFixture.SavedQuery);

        var opening = AssertWaitsOnTheGlassWindow(returned);
        var claimed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Importing, claimed.State);
        Assert.NotNull(claimed.CallbackConsumedAtUtc);
        using (var page = await workspace.Client.GetAsync(opening))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains(
                Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.BringingBack,
                WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()),
                StringComparison.Ordinal);
        }
        Assert.True(await workspace.PendingAsync(opening));
        using (var early = await workspace.Client.GetAsync(opening + "?handler=Go"))
        {
            Assert.Equal(opening, AssertWaitsOnTheGlassWindow(early));
        }
        using (var repeated = await workspace.Client.GetAsync(
            CallbackRoute + correlation + GlassProviderFixture.SavedQuery))
        {
            Assert.Equal(opening, AssertWaitsOnTheGlassWindow(repeated));
        }

        importGate.SetResult();
        using var finished = await workspace.FollowAsync(opening);

        await AssertHandsBackToTheEstimateSectionAsync(finished, workspace.CaseId);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, Assert.Single(await workspace.SessionsAsync()).State);
        Assert.Equal(1, workspace.Mva.Count("GET /ere/ere-callback/"));
        Assert.Single(await workspace.EstimatesAsync());
    }

    /// <summary>
    /// A repeated return reads back what the first one produced: the same
    /// session, and no second Draft.
    /// </summary>
    [Fact]
    public async Task TheSameReturnDeliveredTwiceRecordsNothingASecondTime()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        using (var first = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(first, workspace.CaseId);
        }
        var consumedAtUtc = Assert.Single(await workspace.SessionsAsync()).CallbackConsumedAtUtc;
        var completedVersion = await workspace.CaseVersionAsync();

        using var again = await workspace.ReturnAsync(correlation);

        await AssertHandsBackToTheEstimateSectionAsync(again, workspace.CaseId);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Completed, session.State);
        Assert.Equal(consumedAtUtc, session.CallbackConsumedAtUtc);
        Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(2, (await workspace.RetainedMediaTypesAsync()).Count);
        Assert.Equal(completedVersion, await workspace.CaseVersionAsync());
    }

    [Fact]
    public async Task RefusedReturnReopensSameVehicleAndEstimateUntilItsSuccessfulImportLinksTheSpec()
    {
        var clock = new GlassRepairEstimateGatewayTests.TestClock(FixedUtcNow);
        await using var workspace = await Workspace.CreateAsync(clock: clock);
        await workspace.ClaimLeaseAsync();

        var firstCorrelation = await workspace.LaunchAndReadCorrelationAsync();
        var first = Assert.Single(await workspace.SessionsAsync());
        var refusedXml = GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ");
        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, refusedXml, ContentType: "application/xml"));
        using (var refused = await workspace.ReturnAsync(firstCorrelation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        }
        Assert.Equal(GlassRepairEstimateSessionState.Failed, (await workspace.SessionsAsync()).Single().State);
        Assert.Empty(await workspace.EstimatesAsync());
        var vehicleCreations = workspace.Mva.Count("GET /index/create-new-vehicle");

        using var firstReopen = await workspace.PostGlassAsync(
            "LaunchGlass", FormFor(await workspace.CaseHtmlAsync(), "LaunchGlass"));
        var firstReopenEstimator = ReadEstimator(firstReopen);
        var second = Assert.Single(await workspace.SessionsAsync(), item => item.Id != first.Id);
        Assert.Equal(first.ProviderVehicleId, second.ProviderVehicleId);
        Assert.Equal(first.ProviderEstimateId, second.ProviderEstimateId);
        Assert.Equal(vehicleCreations, workspace.Mva.Count("GET /index/create-new-vehicle"));

        var secondCorrelation = new Uri(Query(firstReopenEstimator.Query)["caller"], UriKind.Absolute)
            .Segments[^1];
        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, refusedXml, ContentType: "application/xml"));
        clock.Offset = TimeSpan.FromSeconds(1);
        using (var secondRefusal = await workspace.ReturnAsync(secondCorrelation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(secondRefusal, workspace.CaseId);
        }
        Assert.Equal(GlassRepairEstimateSessionState.Failed,
            (await workspace.SessionsAsync()).Single(item => item.Id == second.Id).State);

        using var repeatedReopen = await workspace.PostGlassAsync(
            "LaunchGlass", FormFor(await workspace.CaseHtmlAsync(), "LaunchGlass"));
        var repeatedEstimator = ReadEstimator(repeatedReopen);
        var third = Assert.Single(await workspace.SessionsAsync(), item => item.Id != first.Id && item.Id != second.Id);
        Assert.Equal(first.ProviderVehicleId, third.ProviderVehicleId);
        Assert.Equal(first.ProviderEstimateId, third.ProviderEstimateId);
        Assert.Equal(vehicleCreations, workspace.Mva.Count("GET /index/create-new-vehicle"));

        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK,
            GlassEstimateXmlParserTests.GlassExport.BuildXml(), ContentType: "application/xml"));
        var thirdCorrelation = new Uri(Query(repeatedEstimator.Query)["caller"], UriKind.Absolute)
            .Segments[^1];
        clock.Offset = TimeSpan.FromSeconds(2);
        using (var returned = await workspace.ReturnAsync(thirdCorrelation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }

        var completed = (await workspace.SessionsAsync()).Single(item => item.Id == third.Id);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, completed.State);
        var landedSpec = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, landedSpec.Source.Route);
        await workspace.AssertGlassLinkAsync(landedSpec.SpecificationId, first.ProviderVehicleId!, first.ProviderEstimateId!);

        var emptySpec = await workspace.SeedEmptySpecAsync();
        using var afterImportPage = await workspace.Client.GetAsync(
            $"/Cases/{workspace.CaseId:D}?section=estimate&estimate={emptySpec:D}");
        var afterImportHtml = await afterImportPage.Content.ReadAsStringAsync();
        var freshForm = FormFor(afterImportHtml, "LaunchGlass");
        using var afterImport = await workspace.PostGlassAsync("LaunchGlass", freshForm);
        var freshEstimator = ReadEstimator(afterImport);
        var latest = Assert.Single(await workspace.SessionsAsync(), item => item.Id != first.Id
            && item.Id != second.Id && item.Id != third.Id);
        Assert.False((await workspace.ProviderStateAsync(latest.Id)).GetProperty("linked").GetBoolean());
        Assert.Equal(vehicleCreations + 1, workspace.Mva.Count("GET /index/create-new-vehicle"));
        Assert.NotNull(freshEstimator);
    }

    [Fact]
    public async Task RefusedReturnReopenSupersedesSameVehicleConnectorAndColleagueSessionsInSql()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        var refusedXml = GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ");
        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, refusedXml, ContentType: "application/xml"));
        using (var refused = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        }
        var failed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        var connectorId = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(FixtureAccount),
            providerVehicleId: failed.ProviderVehicleId);
        var colleagueId = await workspace.SeedColleagueAsync("glass-reopen-colleague");
        var staffSessionId = await workspace.SeedStaffSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(ColleagueAccount),
            failed.ProviderVehicleId!,
            colleagueId);
        var vehicleCreations = workspace.Mva.Count("GET /index/create-new-vehicle");

        var reopened = await workspace.LaunchThroughGatewayAsync("sql-refused-takeover");

        var sessions = await workspace.SessionsAsync();
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(sessions, item => item.Id == connectorId).State);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(sessions, item => item.Id == staffSessionId).State);
        Assert.Equal(failed.ProviderVehicleId, reopened.ProviderVehicleId);
        Assert.Equal(failed.ProviderEstimateId, reopened.ProviderEstimateId);
        Assert.Equal(vehicleCreations, workspace.Mva.Count("GET /index/create-new-vehicle"));
    }

    [Fact]
    public async Task RefusedReturnReopenRefusesSameVehicleConnectorMidImportBeforeSqlLaunchOrGlassContact()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        var refusedXml = GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ");
        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, refusedXml, ContentType: "application/xml"));
        using (var refused = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        }
        var failed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        var connectorId = await workspace.SeedConnectorSessionAsync(
            workspace.CaseId,
            GlassAccountKey.Of(FixtureAccount),
            GlassRepairEstimateSessionState.Importing,
            providerVehicleId: failed.ProviderVehicleId);
        var requestsBefore = workspace.Mva.Requests.Count;

        var conflict = await Assert.ThrowsAsync<GlassRepairEstimateSessionConflictException>(
            () => workspace.LaunchThroughGatewayAsync("sql-refused-importing-takeover"));

        Assert.Equal(GlassRepairEstimateSessionConflict.Importing, conflict.Conflict);
        Assert.Equal(requestsBefore, workspace.Mva.Requests.Count);
        var sessions = await workspace.SessionsAsync();
        Assert.Equal(2, sessions.Count);
        Assert.Equal(GlassRepairEstimateSessionState.Importing, Assert.Single(sessions, item => item.Id == connectorId).State);
        Assert.Equal(GlassRepairEstimateSessionState.Failed, Assert.Single(sessions, item => item.Id == failed.Id).State);
    }

    [Fact]
    public async Task RefusedRealVehicleReopenWithChangedCaseRegistrationStopsBeforeSqlLaunchOrGlassContact()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        var refusedXml = GlassEstimateXmlParserTests.GlassExport.BuildXml(registration: "ZZ99ZZZ");
        workspace.Mva.Set("GET /ndp_download/", new(HttpStatusCode.OK, refusedXml, ContentType: "application/xml"));
        using (var refused = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        }
        var failed = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Failed, failed.State);
        Assert.False((await workspace.ProviderStateAsync(failed.Id)).GetProperty("placeholder").GetBoolean());
        await workspace.ChangeRegistrationAsync("XY65ZZZ");
        var requestsBefore = workspace.Mva.Requests.Count;

        var refusal = await Assert.ThrowsAsync<GlassRepairEstimateRefusalException>(
            () => workspace.LaunchThroughGatewayAsync("sql-refused-changed-registration"));

        Assert.Contains("registration has changed", refusal.Message, StringComparison.Ordinal);
        Assert.Equal(requestsBefore, workspace.Mva.Requests.Count);
        Assert.Equal(GlassRepairEstimateSessionState.Failed,
            Assert.Single(await workspace.SessionsAsync()).State);
    }

    /// <summary>
    /// A signed-in stranger cannot spend a session they did not launch, and the
    /// refusal leaves the return address usable by the Engineer who owns it.
    /// </summary>
    [Fact]
    public async Task AnotherEngineersReturnIsRefusedWithoutSpendingTheCallback()
    {
        await using var workspace = await Workspace.CreateAsync();
        var correlation = await workspace.SeedAnotherEngineersSessionAsync();

        using var refused = await workspace.ReturnAsync(correlation);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Null(session.CallbackConsumedAtUtc);
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
    }

    /// <summary>
    /// Only the gateway's own refusal of a return is reported as one. Any
    /// other failure inside it is a fault: it surfaces as a server error, and
    /// the session it was about is exactly as it was, with its return still
    /// the owner's to deliver.
    /// </summary>
    [Fact]
    public async Task AnUnrelatedGatewayFailureOnTheReturnSurfacesAndSpendsNothing()
    {
        var fault = new GatewayFault();
        await using var workspace = await Workspace.CreateAsync(fault: fault);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        fault.OnComplete = true;

        using var failed = await workspace.ReturnAsync(correlation);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Null(session.CallbackConsumedAtUtc);
        Assert.Equal(0, workspace.Mva.Count("GET /ere/ere-callback/"));

        fault.OnComplete = false;
        using var delivered = await workspace.ReturnAsync(correlation);
        await AssertHandsBackToTheEstimateSectionAsync(delivered, workspace.CaseId);
        Assert.NotNull(Assert.Single(await workspace.SessionsAsync()).CallbackConsumedAtUtc);
    }

    /// <summary>A return that names no session Pegasus is waiting for.</summary>
    [Fact]
    public async Task AReturnThatNamesNoSessionIsNotFound()
    {
        await using var workspace = await Workspace.CreateAsync();

        using var missing = await workspace.ReturnAsync(NewCorrelation());

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    /// <summary>
    /// The provider composes the request, so it carries no staff antiforgery
    /// token. A posted return is read exactly like a navigated one: refused on
    /// the token in its own path, never on a form token it cannot have.
    /// </summary>
    [Fact]
    public async Task APostedReturnIsReadTheSameWayAndNeverRefusedForAMissingFormToken()
    {
        await using var workspace = await Workspace.CreateAsync();

        using var posted = await workspace.Client.PostAsync(
            CallbackRoute + NewCorrelation() + GlassProviderFixture.SavedQuery,
            new FormUrlEncodedContent(new Dictionary<string, string>()));

        Assert.Equal(HttpStatusCode.NotFound, posted.StatusCode);
    }

    /// <summary>
    /// The provider composes the request, so it carries no staff session: the
    /// operator signs in and comes back to the same address, whole.
    /// </summary>
    [Fact]
    public async Task AReturnThatArrivesSignedOutIsSentToSignInWithItsOwnAddress()
    {
        await using var workspace = await Workspace.CreateAsync();
        var correlation = NewCorrelation();
        using var request = new HttpRequestMessage(
            HttpMethod.Get, CallbackRoute + correlation + GlassProviderFixture.SavedQuery);
        request.Headers.Add("X-Test-Anonymous", "true");

        using var challenged = await workspace.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, challenged.StatusCode);
        var location = challenged.Headers.Location!.ToString();
        Assert.StartsWith("/Account/SignIn?ReturnUrl=", location, StringComparison.Ordinal);
        var returnUrl = Uri.UnescapeDataString(location["/Account/SignIn?ReturnUrl=".Length..]);
        Assert.Equal(CallbackRoute + correlation + GlassProviderFixture.SavedQuery, returnUrl);
    }

    /// <summary>
    /// The staff cookie is SameSite=Strict and the provider's return is a
    /// cross-site navigation, so the browser withholds the cookie on that first
    /// arrival. The return is answered with a bounce through Pegasus's own
    /// origin, to exactly the same address, and nothing is spent.
    /// </summary>
    [Fact]
    public async Task AReturnThatArrivesCrossSiteWithoutTheCookieBouncesThroughItsOwnOrigin()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        using var request = new HttpRequestMessage(
            HttpMethod.Get, CallbackRoute + correlation + GlassProviderFixture.SavedQuery);
        request.Headers.Add("X-Test-Anonymous", "true");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var bounced = await workspace.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, bounced.StatusCode);
        Assert.Contains(
            "data-glass-bounce=\"" + CallbackRoute + correlation + GlassProviderFixture.SavedQuery.Replace("&", "&amp;", StringComparison.Ordinal) + "\"",
            await bounced.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
    }

    /// <summary>
    /// The return route is anonymous-reachable by construction, so it is rate
    /// limited per client. The policy is the host's; this proves it is attached
    /// to this route.
    /// </summary>
    [Fact]
    public async Task TheReturnRouteIsRateLimitedPerClient()
    {
        await using var workspace = await Workspace.CreateAsync();
        const int permitted = 30;
        for (var attempt = 0; attempt < permitted; attempt++)
        {
            using var allowed = await workspace.ReturnAsync(NewCorrelation());
            Assert.Equal(HttpStatusCode.NotFound, allowed.StatusCode);
        }

        using var limited = await workspace.ReturnAsync(NewCorrelation());

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    // --------------------------------------------------------------- the wait

    /// <summary>
    /// The staff member left edit mode while Glass's was open, so the launch's
    /// edit authority is spent. Nobody holds the Case, so the return takes a
    /// fresh lease for the returning staff member and lands the estimate as
    /// the repair spec in use.
    /// </summary>
    [Fact]
    public async Task AReturnWhoseLaunchLeaseEndedTakesAFreshLeaseAndLandsTheSpecInUse()
    {
        await using var workspace = await Workspace.CreateAsync();
        var card = await workspace.SetStandardRateAsync(80m);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        await workspace.FinishEditingAsync();

        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }

        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Null(session.FailureCode);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, session.State);
        var estimate = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, estimate.Source.Route);
        Assert.True(estimate.IsCurrent);
        Assert.Equal(new EstimateRateSnapshot(card.Id, card.Version, 80m), estimate.Details.Rate);
        Assert.Equal(BothDocuments, await workspace.RetainedMediaTypesAsync());
    }

    /// <summary>
    /// The return has already succeeded when the landing's own Case read
    /// faults: the estimate stays held for Resume, nothing is imported, and
    /// the operator is handed back to the Estimate section with the session
    /// as it stands rather than an error page.
    /// </summary>
    [Fact]
    public async Task AReturnWhoseCaseReadFaultsKeepsTheEstimateHeldAndReportsTheSession()
    {
        var fault = new CaseReadFault();
        await using var workspace = await Workspace.CreateAsync(caseReadFault: fault);
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        await workspace.FinishEditingAsync();
        fault.Armed = true;

        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }
        fault.Armed = false;

        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.AwaitingImport, session.State);
        Assert.NotNull(session.CallbackConsumedAtUtc);
        Assert.Empty(await workspace.EstimatesAsync());
    }

    /// <summary>
    /// The same return while the staff member is back in edit mode under a
    /// new lease (a.QDOS26070, 6 October 2026: the Case handed on and taken
    /// back into edit mode while the estimator was open): the launch's lease
    /// no longer imports, so the estimate lands under the session they now
    /// hold, as a Resume would, without ending it. Nothing waits for Resume.
    /// </summary>
    [Fact]
    public async Task AReturnWhileTheStaffMemberHoldsTheCaseAgainLandsTheEstimateUnderTheirSession()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        await workspace.FinishEditingAsync();
        await workspace.ClaimLeaseAsync();
        var holder = await workspace.LeaseHolderAsync();
        Assert.Equal(DevelopmentOfflineIdentity.AdministratorId.ToString("D"), holder);
        var heldVersion = await workspace.CaseVersionAsync();

        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }

        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Null(session.FailureCode);
        Assert.Equal(GlassRepairEstimateSessionState.Completed, session.State);
        var estimate = Assert.Single(await workspace.EstimatesAsync());
        Assert.Equal(RepairSpecificationSourceRoute.Glasses, estimate.Source.Route);
        Assert.True(estimate.IsCurrent);
        Assert.Equal(2, (await workspace.RetainedMediaTypesAsync()).Count);
        // The landing advanced the Case under the same session: the staff
        // member still holds it, and their page catches up on the import.
        Assert.Equal(holder, await workspace.LeaseHolderAsync());
        Assert.Equal(heldVersion + 1, await workspace.CaseVersionAsync());
    }

    /// <summary>
    /// The same return while another staff member holds the Case: the return
    /// never takes the Case from them, so the estimate waits and nothing is
    /// imported.
    /// </summary>
    [Fact]
    public async Task AReturnWhileAnotherStaffMemberHoldsTheCaseWaitsAndImportsNothing()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var correlation = await workspace.LaunchAndReadCorrelationAsync();
        await workspace.FinishEditingAsync();
        var holder = await workspace.HoldAsAnotherStaffMemberAsync();
        var heldVersion = await workspace.CaseVersionAsync();

        using (var returned = await workspace.ReturnAsync(correlation))
        {
            await AssertHandsBackToTheEstimateSectionAsync(returned, workspace.CaseId);
        }

        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.Null(waiting.FailureCode);
        Assert.Equal(GlassRepairEstimateSessionState.AwaitingImport, waiting.State);
        Assert.Empty(await workspace.EstimatesAsync());
        Assert.Equal(2, (await workspace.RetainedMediaTypesAsync()).Count);
        Assert.Equal(holder, await workspace.LeaseHolderAsync());
        Assert.Equal(heldVersion, await workspace.CaseVersionAsync());
    }

    // -------------------------------------------------------------- the shape

    /// <summary>
    /// The estimator, as the Glass's window reaches it once its work is done:
    /// a redirect, so the address that carries the one-use callback token is
    /// never rendered into a page or a state answer.
    /// </summary>
    internal static Uri ReadEstimator(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var location = response.Headers.Location;
        Assert.NotNull(location);
        Assert.True(location.IsAbsoluteUri, "A launch that opened continues to the provider's estimator.");
        return location;
    }

    /// <summary>
    /// A launch, a resume or an accepted return answers at once and sends the
    /// window to wait in the Glass's window while its provider work runs.
    /// </summary>
    internal static string AssertWaitsOnTheGlassWindow(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var location = response.Headers.Location?.OriginalString;
        Assert.NotNull(location);
        Assert.StartsWith(OpeningRoute, location, StringComparison.Ordinal);
        return location;
    }

    [Fact]
    public async Task GlassControlsReadReturnsCurrentSessionFormsWithoutChangingCaseOrLease()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        var initial = await workspace.LaunchFormAsync();
        using var launched = await workspace.PostGlassAsync("LaunchGlass", initial);
        _ = ReadEstimator(launched);
        var session = Assert.Single(await workspace.SessionsAsync());
        var count = workspace.Mva.Requests.Count;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{workspace.CaseId:D}?handler=GlassSession");
        request.Headers.Add("X-Pegasus-Edit-Lease", initial["editLeaseToken"]);
        using var response = await workspace.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var html = await response.Content.ReadAsStringAsync();
        var glass = FormFor(html, "LaunchGlass");
        var close = FormFor(html, "CloseGlass");
        Assert.Equal(session.Version.ToString(CultureInfo.InvariantCulture), close["expectedSessionVersion"]);
        Assert.Equal(initial["editLeaseToken"], glass["editLeaseToken"]);
        Assert.DoesNotContain("handler=ResumeGlass", html, StringComparison.Ordinal);
        Assert.DoesNotContain("case-edit-form", html, StringComparison.Ordinal);
        Assert.DoesNotContain("ere.test", html, StringComparison.Ordinal);
        Assert.Equal(count, workspace.Mva.Requests.Count);
        Assert.Equal(session, Assert.Single(await workspace.SessionsAsync()));
        using var readOnly = await workspace.Client.GetAsync($"/Cases/{workspace.CaseId:D}?handler=GlassSession");
        Assert.DoesNotContain("data-glass-window", await readOnly.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewRepairSpecIntentSurvivesTheRenderedLaunchFormAndControlsRefresh()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        using var page = await workspace.Client.GetAsync(
            $"/Cases/{workspace.CaseId:D}?section=estimate&estimate=new");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var initialHtml = await page.Content.ReadAsStringAsync();
        var initialForm = FormFor(initialHtml, "LaunchGlass");
        Assert.Equal("new", initialForm["estimate"]);
        Assert.Contains("estimate=new", initialHtml, StringComparison.Ordinal);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/Cases/{workspace.CaseId:D}?handler=GlassSession&estimate=new");
        request.Headers.Add("X-Pegasus-Edit-Lease", initialForm["editLeaseToken"]);
        using var refreshed = await workspace.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var refreshedHtml = await refreshed.Content.ReadAsStringAsync();
        Assert.Equal("new", FormFor(refreshedHtml, "LaunchGlass")["estimate"]);
        Assert.Contains("estimate=new", refreshedHtml, StringComparison.Ordinal);
        Assert.Empty(workspace.Mva.Requests);
    }

    [Fact]
    public async Task StaleClosePreservesTheHoldAndRequiresFreshConfirmation()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.ClaimLeaseAsync();
        using var launched = await workspace.LaunchAsync();
        _ = ReadEstimator(launched);
        var html = await workspace.CaseHtmlAsync();
        var staleClose = FormFor(html, "CloseGlass");
        using var resumed = await workspace.PostGlassAsync("LaunchGlass", FormFor(html, "LaunchGlass"));
        _ = ReadEstimator(resumed);
        var current = Assert.Single(await workspace.SessionsAsync());
        staleClose["reason"] = "Confirmed closed externally";
        staleClose["externalSessionClosed"] = "true";
        using var refused = await workspace.PostAsync("CloseGlass", staleClose);
        Assert.Equal(HttpStatusCode.Found, refused.StatusCode);
        Assert.Equal(current, Assert.Single(await workspace.SessionsAsync()));
        var refreshed = await workspace.CaseHtmlAsync();
        Assert.Contains("Confirm external closure again", refreshed, StringComparison.Ordinal);
        var fresh = FormFor(refreshed, "CloseGlass");
        Assert.Equal(current.Version.ToString(CultureInfo.InvariantCulture), fresh["expectedSessionVersion"]);
        // The Close dialog's press is the confirmation: the redrawn
        // form carries it with the session's current version.
        Assert.Equal("true", fresh["externalSessionClosed"]);
        fresh["reason"] = staleClose["reason"];
        using var closed = await workspace.PostAsync("CloseGlass", fresh);
        Assert.Equal(GlassRepairEstimateSessionState.Cancelled, Assert.Single(await workspace.SessionsAsync()).State);
    }

    [Fact]
    public async Task ControlsRequireSignInAndNeverExposeAnotherEngineersSession()
    {
        await using var workspace = await Workspace.CreateAsync();
        await workspace.SeedAnotherEngineersSessionAsync();
        var session = Assert.Single(await workspace.SessionsAsync());
        using var anonymous = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{workspace.CaseId:D}?handler=GlassSession");
        anonymous.Headers.Add("X-Test-Anonymous", "true");
        using var challenged = await workspace.Client.SendAsync(anonymous);
        Assert.Equal(HttpStatusCode.Redirect, challenged.StatusCode);
        using var ownControls = await workspace.Client.GetAsync($"/Cases/{workspace.CaseId:D}?handler=GlassSession");
        Assert.Equal(HttpStatusCode.OK, ownControls.StatusCode);
        var html = await ownControls.Content.ReadAsStringAsync();
        Assert.DoesNotContain(session.Id.ToString("D"), html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=CloseGlass", html, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=ResumeGlass", html, StringComparison.Ordinal);
        using var missing = await workspace.Client.GetAsync($"/Cases/{Guid.NewGuid():D}?handler=GlassSession");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(session, Assert.Single(await workspace.SessionsAsync()));
        Assert.Empty(workspace.Mva.Requests);
    }

    internal static async Task AssertHandsBackToTheEstimateSectionAsync(HttpResponseMessage response, Guid caseId)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(
            $"data-glass-return=\"/Cases/{caseId:D}?section=estimate\"", html, StringComparison.Ordinal);
        // v52 H: the window's own card in the navless frame, saying it is
        // returning, with no link; a browser without script is reloaded there.
        Assert.Contains("class=\"external-shell\"", html, StringComparison.Ordinal);
        Assert.Contains(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.Returning,
            WebUtility.HtmlDecode(html),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.KeepOpen, html, StringComparison.Ordinal);
        Assert.DoesNotContain("<a ", html, StringComparison.Ordinal);
        Assert.Contains(
            $"<noscript><meta http-equiv=\"refresh\" content=\"0;url=/Cases/{caseId:D}?section=estimate\" /></noscript>",
            html,
            StringComparison.Ordinal);
    }

    internal static string NewCorrelation() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static Dictionary<string, string> Query(string query)
    {
        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            parsed[Uri.UnescapeDataString(part[..separator])] =
                Uri.UnescapeDataString(part[(separator + 1)..]);
        }

        return parsed;
    }

    /// <summary>
    /// One rendered form's own hidden fields, including the antiforgery token
    /// the tag helper writes. Reading the form the operator would submit is
    /// what makes these tests drive the page rather than the handler.
    /// </summary>
    internal static Dictionary<string, string> FormFor(string html, string handler)
    {
        var form = Regex.Match(
            html,
            "<form[^>]*action=\"[^\"]*handler=" + Regex.Escape(handler) + "[^\"&]*\"[^>]*>(?<body>.*?)</form>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.True(form.Success, $"The page must render the {handler} form.");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in Regex.Matches(
            form.Groups["body"].Value, "<input[^>]*>", RegexOptions.IgnoreCase).Cast<Match>())
        {
            var name = Regex.Match(input.Value, "name=\"(?<name>[^\"]*)\"", RegexOptions.IgnoreCase);
            if (!name.Success)
            {
                continue;
            }

            var value = Regex.Match(input.Value, "value=\"(?<value>[^\"]*)\"", RegexOptions.IgnoreCase);
            fields[name.Groups["name"].Value] = WebUtility.HtmlDecode(
                value.Success ? value.Groups["value"].Value : string.Empty);
        }

        return fields;
    }

    internal sealed class GatewayFault
    {
        public Exception? LaunchFailure { get; set; }

        public Exception? ResumeFailure { get; set; }

        public bool OnComplete { get; set; }

        /// <summary>Holds every background import until the test releases it.</summary>
        public TaskCompletionSource? ImportGate { get; set; }

        /// <summary>Holds every background launch until the test releases it.</summary>
        public TaskCompletionSource? LaunchGate { get; set; }

        /// <summary>
        /// Holds every launch's continuation, but not a build's, until the
        /// test releases it: the reopen a build's own work makes waits here.
        /// </summary>
        public TaskCompletionSource? ContinueLaunchGate { get; set; }
    }

    /// <summary>A switch the test flips to make the host's Case read fault.</summary>
    internal sealed class CaseReadFault
    {
        public bool Armed { get; set; }
    }

    private sealed record CapturedLog(string Category, Microsoft.Extensions.Logging.LogLevel Level, string Message);

    private sealed class CapturingLoggerProvider : Microsoft.Extensions.Logging.ILoggerProvider
    {
        private readonly ConcurrentQueue<CapturedLog> entries = new();

        public IReadOnlyList<CapturedLog> Entries => [.. entries];

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) =>
            new CapturingLogger(categoryName, entries);

        public void Dispose() { }

        private sealed class CapturingLogger(
            string category, ConcurrentQueue<CapturedLog> entries) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new(category, logLevel, formatter(state, exception)));
        }
    }

    /// <summary>The host's own Case header read, faulting while the switch is armed.</summary>
    private sealed class FaultingCaseHeaders(IGetCaseHeader inner, CaseReadFault fault) : IGetCaseHeader
    {
        public Task<CaseHeader?> ExecuteAsync(GetCaseHeaderQuery query, CancellationToken cancellationToken) =>
            fault.Armed
                ? throw new InvalidDataException("The Case read faulted on the return.")
                : inner.ExecuteAsync(query, cancellationToken);
    }

    /// <summary>
    /// The real gateway with faults a test can switch on: an unrelated failure
    /// inside a launch or a return, and background launch or import work held
    /// at its start.
    /// </summary>
    private sealed class FaultingGateway(IGlassRepairEstimateGateway inner, GatewayFault fault) : IGlassRepairEstimateGateway
    {
        public Task<GlassRepairEstimateStep> PrepareLaunchAsync(
            GlassRepairEstimateLaunchRequest request, CancellationToken cancellationToken) =>
            fault.LaunchFailure is { } failure
                ? Task.FromException<GlassRepairEstimateStep>(failure)
                : inner.PrepareLaunchAsync(request, cancellationToken);

        public async Task<GlassRepairEstimateSession> ContinueLaunchAsync(
            GlassRepairEstimateContinueRequest request, CancellationToken cancellationToken)
        {
            if (fault.LaunchGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            if (fault.ContinueLaunchGate is { } held)
            {
                await held.Task.WaitAsync(cancellationToken);
            }

            return await inner.ContinueLaunchAsync(request, cancellationToken);
        }

        public async Task<GlassRepairEstimateSession> ContinueBuildAsync(
            GlassRepairEstimateContinueRequest request, CancellationToken cancellationToken)
        {
            if (fault.LaunchGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return await inner.ContinueBuildAsync(request, cancellationToken);
        }

        public Task<GlassRepairEstimateStep> PrepareResumeAsync(
            GlassRepairEstimateResumeRequest request, CancellationToken cancellationToken) =>
            fault.ResumeFailure is { } failure
                ? Task.FromException<GlassRepairEstimateStep>(failure)
                : inner.PrepareResumeAsync(request, cancellationToken);

        public Task<GlassVehiclePicker?> ReadVehiclePickerAsync(
            ActionActor actor, Guid sessionId, GlassTreeQuery? query, CancellationToken cancellationToken) =>
            inner.ReadVehiclePickerAsync(actor, sessionId, query, cancellationToken);

        public Task<GlassRepairEstimateStep> PrepareVehiclePickAsync(
            GlassVehiclePickRequest request, CancellationToken cancellationToken) =>
            inner.PrepareVehiclePickAsync(request, cancellationToken);

        public Task<GlassRepairEstimateStep> PrepareGlassRetryAsync(
            Guid sessionId, long expectedVersion, DateTimeOffset updatedAtUtc, ActionActor? actor,
            CancellationToken cancellationToken) =>
            inner.PrepareGlassRetryAsync(sessionId, expectedVersion, updatedAtUtc, actor, cancellationToken);

        public Task<GlassRepairEstimateStep> AcceptCallbackAsync(
            GlassRepairEstimateCallback callback, CancellationToken cancellationToken) =>
            fault.OnComplete
                ? throw new InvalidOperationException("An unrelated failure inside the gateway.")
                : inner.AcceptCallbackAsync(callback, cancellationToken);

        public Task<GlassRepairEstimateStep> AcceptCallbackAsync(
            GlassRepairEstimateCallback callback, GlassRepairEstimateSessionMaterial material,
            CancellationToken cancellationToken) =>
            fault.OnComplete
                ? throw new InvalidOperationException("An unrelated failure inside the gateway.")
                : inner.AcceptCallbackAsync(callback, material, cancellationToken);

        public async Task<GlassRepairEstimateSession> ContinueImportAsync(
            GlassRepairEstimateContinueRequest request, CancellationToken cancellationToken)
        {
            if (fault.ImportGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return await inner.ContinueImportAsync(request, cancellationToken);
        }

        public Task<GlassRepairEstimateSession> SettleInterruptedAsync(
            ActionActor actor, Guid sessionId, CancellationToken cancellationToken) =>
            inner.SettleInterruptedAsync(actor, sessionId, cancellationToken);

        public Task<GlassRepairEstimateSession> SettleInterruptedAsync(
            ActionActor actor, GlassRepairEstimateSessionMaterial material, CancellationToken cancellationToken) =>
            inner.SettleInterruptedAsync(actor, material, cancellationToken);

        public Task<GlassRepairEstimateSession> CloseAsync(
            GlassRepairEstimateCloseRequest request, CancellationToken cancellationToken) =>
            inner.CloseAsync(request, cancellationToken);

        public Task<Uri?> GetEstimatorUrlAsync(
            ActionActor actor, Guid sessionId, CancellationToken cancellationToken) =>
            inner.GetEstimatorUrlAsync(actor, sessionId, cancellationToken);

        public Task<Uri?> GetEstimatorUrlAsync(
            ActionActor actor, GlassRepairEstimateSessionMaterial material, CancellationToken cancellationToken) =>
            inner.GetEstimatorUrlAsync(actor, material, cancellationToken);

        public Task<GlassRepairEstimateStep> PrepareAutomationLaunchAsync(
            GlassRepairEstimateLaunchRequest request, CancellationToken cancellationToken) =>
            inner.PrepareAutomationLaunchAsync(request, cancellationToken);

        public Task<GlassRepairEstimateSession> ContinueAutomationStartAsync(
            GlassRepairEstimateContinueRequest request, CancellationToken cancellationToken) =>
            inner.ContinueAutomationStartAsync(request, cancellationToken);

        public Task<GlassRepairEstimateStep> PrepareAutomationFinishAsync(
            GlassAutomationFinishRequest request, CancellationToken cancellationToken) =>
            inner.PrepareAutomationFinishAsync(request, cancellationToken);

        public Task<GlassRepairEstimateSession> ContinueAutomationFinishAsync(
            GlassRepairEstimateContinueRequest request, CancellationToken cancellationToken) =>
            inner.ContinueAutomationFinishAsync(request, cancellationToken);

        public Task<GlassAutomationEstimate?> ReadAutomationEstimateAsync(
            ActionActor actor, Guid sessionId, GlassAutomationRead read, CancellationToken cancellationToken) =>
            inner.ReadAutomationEstimateAsync(actor, sessionId, read, cancellationToken);

        public Task<GlassAutomationCatalogue?> SearchAutomationCatalogueAsync(
            GlassAutomationCatalogueQuery query, CancellationToken cancellationToken) =>
            inner.SearchAutomationCatalogueAsync(query, cancellationToken);

        public Task<GlassAutomationPreview?> PreviewAutomationPositionAsync(
            GlassAutomationPositionRequest request, CancellationToken cancellationToken) =>
            inner.PreviewAutomationPositionAsync(request, cancellationToken);

        public Task<GlassAutomationPositionStep?> PrepareAutomationPositionAsync(
            GlassAutomationPositionRequest request, CancellationToken cancellationToken) =>
            inner.PrepareAutomationPositionAsync(request, cancellationToken);

        public Task<GlassAutomationPositionStep> ContinueAutomationPositionAsync(
            GlassAutomationPositionContinueRequest request, CancellationToken cancellationToken) =>
            inner.ContinueAutomationPositionAsync(request, cancellationToken);
    }

    /// <summary>
    /// One Case, one Engineer with a Glass's account, and the scripted provider
    /// on the named client the gateway resolves.
    /// </summary>
    internal sealed class Workspace : IAsyncDisposable
    {
        private readonly IntakeWebApplicationFactory baseFactory;
        private readonly WebApplicationFactory<Program> factory;

        private Workspace(
            IntakeWebApplicationFactory baseFactory,
            WebApplicationFactory<Program> factory,
            HttpClient client,
            ScriptedGlass mva,
            Guid caseId)
        {
            this.baseFactory = baseFactory;
            this.factory = factory;
            Client = client;
            Mva = mva;
            CaseId = caseId;
        }

        public HttpClient Client { get; }

        public ScriptedGlass Mva { get; }

        public Guid CaseId { get; }

        /// <summary>The host's own services, for a test that reads what the host holds in memory.</summary>
        public IServiceProvider Services => factory.Services;

        public static async Task<Workspace> CreateAsync(
            bool credentialed = true,
            string role = StaffRoleNames.Engineer,
            GatewayFault? fault = null,
            CaseReadFault? caseReadFault = null,
            bool liveGlass = true,
            int editorPauseMilliseconds = 0,
            TimeProvider? clock = null,
            Microsoft.Extensions.Logging.ILoggerProvider? logs = null,
            SqlStatementCounter? counter = null)
        {
            var mva = new ScriptedGlass();
            GlassProviderFixture.Script(mva);
            // The suite's fixed instant unless the test brings a clock of its own.
            var baseFactory = new IntakeWebApplicationFactory(
                "Development", true, clock, useIntegrationTestAuthentication: true, commandInterceptor: counter);
            var factory = baseFactory.WithWebHostBuilder(builder =>
            {
                // The offline host composes Glass's only when asked to, and it
                // reads the flag and the Glass's settings at the top of Program,
                // before the host's own configuration callbacks run; host
                // settings are the one channel visible that early.
                foreach (var (key, value) in new Dictionary<string, string?>
                {
                    ["Features:LiveGlass"] = liveGlass ? "true" : "false",
                    ["Glass:MarketValueAssessorBaseUri"] = GlassProviderFixture.MvaBase.AbsoluteUri,
                    ["Glass:EstimatorBaseUri"] = GlassProviderFixture.EstimatorBase.AbsoluteUri,
                    ["Glass:CallbackBaseUri"] = PegasusOrigin,
                    ["Glass:RepairProfileId"] = GlassProviderFixture.ProfileId,
                    ["Glass:ExportPollSeconds"] = "1",
                    ["Glass:ExportTimeoutSeconds"] = "5",
                    ["Glass:EditorPauseMilliseconds"] =
                        editorPauseMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
                {
                    builder.UseSetting(key, value);
                }
                builder.ConfigureTestServices(services =>
                {
                    services.Configure<HttpClientFactoryOptions>(
                        GlassRepairEstimateOptions.HttpClientName,
                        options => options.HttpMessageHandlerBuilderActions.Add(
                            handlerBuilder => handlerBuilder.PrimaryHandler = mva));
                    if (fault is not null)
                    {
                        // The host's own gateway, behind a switch the test flips:
                        // everything else it does is real.
                        services.AddScoped<GlassRepairEstimateGateway>();
                        services.AddScoped<IGlassRepairEstimateGateway>(provider =>
                            new FaultingGateway(provider.GetRequiredService<GlassRepairEstimateGateway>(), fault));
                    }
                    if (logs is not null)
                    {
                        services.AddSingleton(logs);
                    }
                    if (caseReadFault is not null)
                    {
                        services.AddScoped<GetCaseHeader>();
                        services.AddScoped<IGetCaseHeader>(provider =>
                            new FaultingCaseHeaders(provider.GetRequiredService<GetCaseHeader>(), caseReadFault));
                    }
                });
            });

            var caseId = await SeedCaseAsync(factory.Services);
            if (credentialed)
            {
                await SeedCredentialAsync(factory.Services);
            }

            var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri(PegasusOrigin),
            });
            client.DefaultRequestHeaders.Add("X-Test-Roles", role);
            return new(baseFactory, factory, client, mva, caseId);
        }

        public async Task<string> CaseHtmlAsync()
        {
            using var response = await Client.GetAsync($"/Cases/{CaseId:D}?section=estimate");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        public async Task ClaimLeaseAsync()
        {
            using var claimed = await PostAsync("ClaimLease", FormFor(await CaseHtmlAsync(), "ClaimLease"));
            Assert.Equal(HttpStatusCode.Found, claimed.StatusCode);
            Assert.Contains(
                "name=\"editLeaseToken\"", await CaseHtmlAsync(), StringComparison.Ordinal);
        }

        public async Task ChangeRegistrationAsync(string registration)
        {
            var leaseToken = FormFor(await CaseHtmlAsync(), "LaunchGlass")["editLeaseToken"];
            var actor = ActionActor.Staff(
                DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await using var scope = factory.Services.CreateAsyncScope();
            var page = await scope.ServiceProvider.GetRequiredService<IGetCasePageFrame>()
                .ExecuteAsync(new(CaseId, actor, Work: CaseWorkSelector.Current), CancellationToken.None)
                ?? throw new InvalidOperationException("The test Case page was not available.");
            var vehicle = page.Data.Vehicle;
            var mileage = vehicle.Mileage.Current?.Value
                ?? throw new InvalidOperationException("The test Case has no mileage.");
            if (!CaseOdometer.TryParseUnit(vehicle.MileageUnit.Current?.Value, out var mileageUnit))
            {
                throw new InvalidOperationException("The test Case has no mileage unit.");
            }

            await scope.ServiceProvider.GetRequiredService<ISaveCaseWorkspace>().ExecuteAsync(
                new SaveCaseWorkspaceRequest(
                    CaseId,
                    page.Data.Version,
                    actor,
                    $"change-registration-{Guid.NewGuid():N}",
                    null,
                    leaseToken)
                {
                    ClearVehicleData = true,
                    Vehicle = new(
                        registration,
                        vehicle.Make.Current?.Value,
                        vehicle.Model.Current?.Value,
                        new(mileage, mileageUnit, page.Data.Workspace?.VehicleMileageDisplayUnit),
                        null,
                        vehicle.Year.Current?.Value),
                },
                CancellationToken.None);
            await ClaimLeaseAsync();
        }

        public async Task<GlassRepairEstimateCaseFacts> RequireCaseAuthorityAsync(
            long expectedVersion,
            string leaseToken)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateCaseAuthority>()
                .RequireEditAuthorityAsync(
                    ActionActor.Staff(
                        DevelopmentOfflineIdentity.AdministratorId,
                        [StaffRole.Administrator]),
                    CaseId,
                    expectedVersion,
                    leaseToken,
                    CaseWorkSelector.Current,
                    CancellationToken.None);
        }

        public async Task<long> CaseVersionAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            return await context.CaseWorkflows
                .Where(item => item.CaseId == CaseId)
                .Select(item => item.Version)
                .SingleAsync();
        }

        public async Task RemoveCaseFieldAsync(string fieldName)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var fields = await context.Set<CaseDataFieldEntity>()
                .Where(item => item.WorkId == CaseId && item.FieldName == fieldName)
                .ToArrayAsync();
            Assert.NotEmpty(fields);
            context.RemoveRange(fields);
            await context.SaveChangesAsync();
        }

        /// <summary>
        /// Another staff member takes the Case into edit mode, as the Case
        /// row records a live lease.
        /// </summary>
        public async Task<string> HoldAsAnotherStaffMemberAsync()
        {
            var holder = Guid.NewGuid().ToString("D");
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == CaseId);
            Assert.Null(workflow.EditLeaseHolder);
            workflow.EditLeaseHolder = holder;
            workflow.EditLeaseHolderKind = nameof(ActorKind.Staff);
            workflow.EditLeaseTokenHash = new string('A', 64);
            workflow.EditLeaseOperationKey = Guid.NewGuid().ToString("N");
            workflow.EditLeaseExpiresAtUtc = DateTimeOffset.MaxValue;
            await context.SaveChangesAsync();
            return holder;
        }

        public async Task<string?> LeaseHolderAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            return await context.CaseWorkflows
                .Where(item => item.CaseId == CaseId)
                .Select(item => item.EditLeaseHolder)
                .SingleAsync();
        }

        public async Task FinishEditingAsync()
        {
            using var released = await PostAsync("ReleaseLease", FormFor(await CaseHtmlAsync(), "ReleaseLease"));
            Assert.Equal(HttpStatusCode.Found, released.StatusCode);
        }

        public async Task<Dictionary<string, string>> LaunchFormAsync() =>
            FormFor(await CaseHtmlAsync(), "LaunchGlass");

        public async Task<HttpResponseMessage> LaunchAsync() =>
            await PostGlassAsync("LaunchGlass", await LaunchFormAsync());

        public async Task<GlassRepairEstimateSession> LaunchThroughGatewayAsync(string operationKey)
        {
            var leaseToken = FormFor(await CaseHtmlAsync(), "ReleaseLease")["editLeaseToken"];
            var actor = ActionActor.Staff(
                DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await using var scope = factory.Services.CreateAsyncScope();
            var gateway = scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateGateway>();
            var step = await gateway.PrepareLaunchAsync(
                new GlassRepairEstimateLaunchRequest(
                    actor,
                    CaseId,
                    await CaseVersionAsync(),
                    leaseToken,
                    operationKey,
                    Guid.NewGuid()),
                CancellationToken.None);
            return step.Continuation == GlassRepairEstimateContinuation.Launch
                ? await gateway.ContinueLaunchAsync(new(actor, step.Session.Id), CancellationToken.None)
                : step.Session;
        }

        /// <summary>
        /// The one-use token the provider will return with, read where the
        /// operator's browser reads it: out of the address they were sent to.
        /// </summary>
        public async Task<string> LaunchAndReadCorrelationAsync()
        {
            using var launched = await LaunchAsync();
            var estimator = ReadEstimator(launched);
            return new Uri(Query(estimator.Query)["caller"], UriKind.Absolute).Segments[^1];
        }

        /// <summary>The provider's return, followed through the Glass's window as the browser follows it.</summary>
        public async Task<HttpResponseMessage> ReturnAsync(string correlation) =>
            await SettleAsync(await Client.GetAsync(CallbackRoute + correlation + GlassProviderFixture.SavedQuery));

        public Task<HttpResponseMessage> PostAsync(string handler, Dictionary<string, string> fields) =>
            Client.PostAsync(
                $"/Cases/{CaseId:D}?section=estimate&handler={handler}",
                new FormUrlEncodedContent(fields));

        /// <summary>A Glass's form posted from the Case, followed through the Glass's window.</summary>
        public async Task<HttpResponseMessage> PostGlassAsync(string handler, Dictionary<string, string> fields) =>
            await SettleAsync(await PostAsync(handler, fields));

        /// <summary>
        /// Where a Glass's answer finally leaves the window: an answer that
        /// waits in the Glass's window is followed until its work is done;
        /// any other answer is the answer.
        /// </summary>
        public async Task<HttpResponseMessage> SettleAsync(HttpResponseMessage response)
        {
            if (response.StatusCode != HttpStatusCode.Redirect
                || response.Headers.Location?.OriginalString is not { } location
                || !location.StartsWith(OpeningRoute, StringComparison.Ordinal))
            {
                return response;
            }

            var opening = AssertWaitsOnTheGlassWindow(response);
            response.Dispose();
            using (var page = await Client.GetAsync(opening))
            {
                Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            }

            var went = await FollowAsync(opening);
            if (!AnswerPickerBlank
                || went.StatusCode != HttpStatusCode.Redirect
                || went.Headers.Location?.OriginalString is not { } picker
                || !picker.StartsWith(VehicleRoute, StringComparison.Ordinal))
            {
                return went;
            }

            // A plate Glass's does not know waits for the vehicle (round v65):
            // Open on a blank vehicle reaches the placeholder these checks
            // were written for.
            went.Dispose();
            using var page2 = await Client.GetAsync(picker);
            Assert.Equal(HttpStatusCode.OK, page2.StatusCode);
            var blank = FormFor(await page2.Content.ReadAsStringAsync(), "Blank");
            return await SettleAsync(await Client.PostAsync(picker + "?handler=Blank", new FormUrlEncodedContent(blank)));
        }

        /// <summary>
        /// Whether a launch that meets the vehicle picker answers it with Open
        /// on a blank vehicle; the picker's own checks turn this off.
        /// </summary>
        public bool AnswerPickerBlank { get; set; } = true;

        /// <summary>Whether the Glass's window still waits on background work, as its script asks.</summary>
        public async Task<bool> PendingAsync(string opening)
        {
            using var state = await Client.GetAsync(opening + "?handler=State");
            Assert.Equal(HttpStatusCode.OK, state.StatusCode);
            Assert.True(state.Headers.CacheControl?.NoStore);
            using var json = JsonDocument.Parse(await state.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("pending").GetBoolean();
        }

        /// <summary>Waits in the Glass's window as its script does, then continues.</summary>
        public async Task<HttpResponseMessage> FollowAsync(string opening)
        {
            for (var attempt = 0; await PendingAsync(opening); attempt++)
            {
                Assert.True(attempt < 300, "The Glass's background work did not finish.");
                await Task.Delay(TimeSpan.FromMilliseconds(100));
            }

            return await Client.GetAsync(opening + "?handler=Go");
        }

        /// <summary>
        /// A launch prepared through the host's own gateway whose provider work
        /// never ran, as a host that stopped straight after the claim leaves it.
        /// </summary>
        public async Task<GlassRepairEstimateSession> PrepareLaunchWithoutWorkAsync()
        {
            var form = await LaunchFormAsync();
            await using var scope = factory.Services.CreateAsyncScope();
            var step = await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateGateway>()
                .PrepareLaunchAsync(
                    new GlassRepairEstimateLaunchRequest(
                        Owner,
                        CaseId,
                        await CaseVersionAsync(),
                        form["editLeaseToken"],
                        Guid.NewGuid().ToString("N"),
                        Guid.NewGuid()),
                    CancellationToken.None);
            Assert.Equal(GlassRepairEstimateContinuation.Launch, step.Continuation);
            return step.Session;
        }

        /// <summary>
        /// A return accepted through the host's own gateway whose import never
        /// ran, as a host that stopped straight after the claim leaves it.
        /// </summary>
        public async Task<GlassRepairEstimateSession> AcceptReturnWithoutWorkAsync(string correlation)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var read = await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionReader>()
                .FindByCallbackAsync(correlation, CancellationToken.None);
            Assert.NotNull(read);
            var session = read.Session;
            var step = await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateGateway>()
                .AcceptCallbackAsync(
                    new GlassRepairEstimateCallback(
                        Owner, session.Id, session.Version, correlation, GlassProviderFixture.SavedQuery),
                    CancellationToken.None);
            Assert.Equal(GlassRepairEstimateContinuation.Import, step.Continuation);
            return step.Session;
        }

        /// <summary>The signed-in staff member every request of this workspace is made as.</summary>
        private static ActionActor Owner =>
            ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        public async Task<IReadOnlyList<GlassRepairEstimateSession>> SessionsAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var reader = scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionReader>();
            // Each session by its own id: a staff member's second session on
            // the Case is read as itself, not as their newest one. A
            // connector's is read as its person's newest on the Case.
            var ids = await context.Set<GlassRepairEstimateSessionEntity>()
                .AsNoTracking()
                .OrderBy(entity => entity.CreatedAtUtc)
                .Select(entity => new { entity.Id, entity.UserId, entity.CaseId, entity.OwnerKind })
                .ToArrayAsync();
            var sessions = new List<GlassRepairEstimateSession>();
            foreach (var id in ids)
            {
                sessions.Add((id.OwnerKind == GlassSessionOwner.Automation
                        ? await reader.GetAutomationForCaseAsync(id.CaseId, id.UserId, CancellationToken.None)
                        : await reader.GetOwnAsync(id.Id, id.UserId, CancellationToken.None))
                    ?? throw new InvalidOperationException("The recorded session could not be read back."));
            }

            return sessions;
        }

        /// <summary>The Standard labour-rate card at a rate, as an Administrator sets it.</summary>
        public async Task<LabourRateCard> SetStandardRateAsync(decimal hourlyRate)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ILabourRateCardStore>();
            var standard = LabourRateCardAdministration.ForNewSpecification(await store.ListAsync(CancellationToken.None))!;
            return await store.SaveAsync(
                new(standard.Id, hourlyRate, standard.Version,
                    ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
                    "Set rate", $"rate-card-{Guid.NewGuid():N}"),
                CancellationToken.None);
        }

        /// <summary>
        /// A repair spec made outside Pegasus, Current on the Case and
        /// belonging to no Glass's estimate: a special operation by its
        /// Glass's name at a price of its own, and a part.
        /// </summary>
        public async Task<Guid> SeedOutsideSpecAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var actor = DevelopmentOfflineIdentity.AdministratorId.ToString("D");
            var specification = new CaseRepairSpecificationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = CaseId,
                Version = 1,
                State = nameof(RepairSpecificationState.Draft),
                SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
                CreatedBy = actor,
                CreationOperationKey = $"outside-estimate:{Guid.NewGuid():N}",
                CreatedAtUtc = FixedUtcNow,
                Name = "Repairer",
                LabourRate = 60m,
                VatPercent = 20m,
                IsCurrent = true,
            };
            specification.Lines.Add(new CaseEstimateLineEntity
            {
                Id = Guid.NewGuid(),
                WorkId = CaseId,
                RepairSpecification = specification,
                Position = 1,
                LineType = "specialist_fixed",
                Description = ".Assessment Damage Appraisal Charge",
                Price = 150m,
                RecordedByKind = nameof(ActorKind.Staff),
                RecordedBy = actor,
                RecordedAtUtc = FixedUtcNow,
            });
            specification.Lines.Add(new CaseEstimateLineEntity
            {
                Id = Guid.NewGuid(),
                WorkId = CaseId,
                RepairSpecification = specification,
                Position = 2,
                LineType = "new_part",
                Description = "Bonnet",
                Price = 310m,
                Quantity = 1,
                RecordedByKind = nameof(ActorKind.Staff),
                RecordedBy = actor,
                RecordedAtUtc = FixedUtcNow,
            });
            context.Set<CaseRepairSpecificationEntity>().Add(specification);
            await context.SaveChangesAsync();
            return specification.Id;
        }

        public async Task<IReadOnlyList<RepairSpecificationVersion>> EstimatesAsync(
            CaseWorkSelector work = CaseWorkSelector.Current)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            return await scope.ServiceProvider
                .GetRequiredService<IListCaseEstimates>()
                .ExecuteAsync(CaseId, work, CancellationToken.None);
        }

        public async Task<System.Text.Json.JsonElement> ProviderStateAsync(Guid sessionId)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var protectedState = await context.Set<GlassRepairEstimateSessionEntity>()
                .Where(item => item.Id == sessionId)
                .Select(item => item.ProtectedSession)
                .SingleAsync();
            var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector(GlassRepairEstimateGateway.ProtectionPurpose);
            using var document = System.Text.Json.JsonDocument.Parse(protector.Unprotect(protectedState));
            return document.RootElement.Clone();
        }

        public async Task AssertGlassLinkAsync(Guid specificationId, string vehicleId, string estimateId)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var specification = await context.Set<CaseRepairSpecificationEntity>()
                .SingleAsync(item => item.Id == specificationId && item.WorkId == CaseId);
            Assert.Equal(vehicleId, specification.GlassVehicleId);
            Assert.Equal(estimateId, specification.GlassEstimateId);
        }

        public async Task<Guid> SeedEmptySpecAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var existing = await context.Set<CaseRepairSpecificationEntity>()
                .Where(item => item.WorkId == CaseId)
                .ToArrayAsync();
            foreach (var current in existing.Where(item => item.IsCurrent))
            {
                current.IsCurrent = false;
            }

            var specification = new CaseRepairSpecificationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = CaseId,
                Version = existing.Select(item => item.Version).DefaultIfEmpty(0).Max() + 1,
                State = nameof(RepairSpecificationState.Draft),
                SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
                CreatedBy = DevelopmentOfflineIdentity.AdministratorId.ToString("D"),
                CreationOperationKey = $"empty-estimate:{Guid.NewGuid():N}",
                CreatedAtUtc = FixedUtcNow.AddSeconds(1),
                Name = "Empty",
                VatPercent = 20m,
                IsCurrent = true,
            };
            context.Add(specification);
            await context.SaveChangesAsync();
            return specification.Id;
        }

        /// <summary>Every confirmed document the Case now holds, in a stable order.</summary>
        public async Task<IReadOnlyList<string>> RetainedMediaTypesAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var caseId = CaseId;
            return await context.Set<DocumentOccurrenceEntity>()
                .AsNoTracking()
                .Where(occurrence => occurrence.CaseId == caseId)
                .Join(
                    context.Set<DocumentVersionEntity>().AsNoTracking(),
                    occurrence => occurrence.VersionId,
                    version => version.Id,
                    (_, version) => version)
                .Where(version => version.CustodyStatus == DocumentCustodyStatus.Confirmed)
                .Select(version => version.MediaType)
                .OrderBy(mediaType => mediaType)
                .ToArrayAsync();
        }

        /// <summary>
        /// A live session for this Case owned by a different Engineer, written
        /// through the real store so the callback resolves it exactly as it
        /// resolves one this browser launched.
        /// </summary>
        /// <summary>
        /// This Engineer's own live session on some other Case, as the reader
        /// finds it: the account is theirs and the session holds it.
        /// </summary>
        public async Task<Guid> SeedOwnSessionElsewhereAsync()
        {
            var otherCaseId = await SeedCaseAsync(factory.Services, "GLAS31002");
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
                new GlassRepairEstimateSessionMaterial(
                    new GlassRepairEstimateSession(
                        Guid.NewGuid(),
                        otherCaseId,
                        DevelopmentOfflineIdentity.AdministratorId,
                        CredentialGeneration: 1,
                        // The login the session holds is this Engineer's own,
                        // keyed by the one rule (GlassAccountKey).
                        GlassAccountKey.Of(FixtureAccount),
                        GlassRepairEstimateSessionState.Active,
                        Version: 0,
                        OperationKey: Guid.NewGuid().ToString("N"),
                        FixedUtcNow,
                        ProviderVehicleId: null,
                        ProviderEstimateId: null,
                        FailureCode: null),
                    protectedProviderState: "protected:fixture:not-a-secret",
                    GlassRepairEstimateGateway.CallbackDigestOf(NewCorrelation())),
                CancellationToken.None);
            return otherCaseId;
        }

        /// <summary>
        /// A session a connector runs on a Case, for the viewer unless
        /// another person is named: it holds the login whose key it carries.
        /// Written through the real store, so the row is the one the
        /// connector's start writes.
        /// </summary>
        public async Task<Guid> SeedConnectorSessionAsync(
            Guid caseId,
            string accountKey,
            GlassRepairEstimateSessionState state = GlassRepairEstimateSessionState.Active,
            Guid? pegasusUserId = null,
            int createdMinutesLater = 0,
            string? providerVehicleId = null)
        {
            var sessionId = Guid.NewGuid();
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
                new GlassRepairEstimateSessionMaterial(
                    new GlassRepairEstimateSession(
                        sessionId,
                        caseId,
                        pegasusUserId ?? DevelopmentOfflineIdentity.AdministratorId,
                        CredentialGeneration: 1,
                        accountKey,
                        state,
                        Version: 0,
                        OperationKey: "mcp:" + Guid.NewGuid().ToString("N"),
                        FixedUtcNow.AddMinutes(createdMinutesLater),
                        ProviderVehicleId: providerVehicleId,
                        ProviderEstimateId: null,
                        FailureCode: null)
                    {
                        OwnerKind = ActorKind.Automation,
                    },
                    protectedProviderState: "protected:fixture:not-a-secret",
                    GlassRepairEstimateGateway.CallbackDigestOf(NewCorrelation())),
                CancellationToken.None);
            return sessionId;
        }

        public async Task<Guid> SeedStaffSessionAsync(
            Guid caseId, string accountKey, string providerVehicleId, Guid staffId)
        {
            var sessionId = Guid.NewGuid();
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
                new GlassRepairEstimateSessionMaterial(
                    new GlassRepairEstimateSession(
                        sessionId,
                        caseId,
                        staffId,
                        CredentialGeneration: 1,
                        accountKey,
                        GlassRepairEstimateSessionState.Active,
                        Version: 0,
                        OperationKey: "staff:" + Guid.NewGuid().ToString("N"),
                        FixedUtcNow,
                        ProviderVehicleId: providerVehicleId,
                        ProviderEstimateId: null,
                        FailureCode: null),
                    protectedProviderState: "protected:fixture:not-a-secret",
                    GlassRepairEstimateGateway.CallbackDigestOf(NewCorrelation())),
                CancellationToken.None);
            return sessionId;
        }

        public AsyncServiceScope CreateScope() => factory.Services.CreateAsyncScope();

        /// <summary>Another member of staff's account, so the page can name them.</summary>
        public Task<Guid> SeedColleagueAsync(string userName) =>
            DesktopSignInTestSupport.CreateStaffAsync(factory, userName, StaffRole.Engineer);

        /// <summary>Another Case on this host, for a session held elsewhere.</summary>
        public Task<Guid> SeedOtherCaseAsync(string reference) => SeedCaseAsync(factory.Services, reference);

        public async Task<string> SeedAnotherEngineersSessionAsync()
        {
            var correlation = NewCorrelation();
            await using var scope = factory.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var otherUserId = Guid.NewGuid();
            context.Users.Add(new PegasusIdentityUser
            {
                Id = otherUserId,
                UserName = "b.engineer",
                NormalizedUserName = "B.ENGINEER",
                IsEnabled = true,
                MustChangePassword = false,
                SecurityStamp = Guid.NewGuid().ToString("N"),
                ConcurrencyStamp = Guid.NewGuid().ToString("N"),
            });
            await context.SaveChangesAsync();

            await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
                new GlassRepairEstimateSessionMaterial(
                    new GlassRepairEstimateSession(
                        Guid.NewGuid(),
                        CaseId,
                        otherUserId,
                        CredentialGeneration: 1,
                        OtherAccountKey,
                        GlassRepairEstimateSessionState.Active,
                        Version: 0,
                        OperationKey: Guid.NewGuid().ToString("N"),
                        FixedUtcNow,
                        ProviderVehicleId: null,
                        ProviderEstimateId: null,
                        FailureCode: null),
                    // Opaque to every layer that stores it; nothing in this test
                    // asks anything of its contents.
                    protectedProviderState: "protected:fixture:not-a-secret",
                    GlassRepairEstimateGateway.CallbackDigestOf(correlation)),
                CancellationToken.None);
            return correlation;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await factory.DisposeAsync();
            baseFactory.Dispose();
        }

        private static async Task SeedCredentialAsync(IServiceProvider services)
        {
            await using var scope = services.CreateAsyncScope();
            var administrator = ActionActor.Staff(
                DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var account = await scope.ServiceProvider.GetRequiredService<IGetStaffAccount>().ExecuteAsync(
                new(administrator, DevelopmentOfflineIdentity.AdministratorId), CancellationToken.None);
            var staffAccount = account?.Account ?? throw new InvalidOperationException("The seeded staff account was not found.");
            await scope.ServiceProvider.GetRequiredService<IPerUserExternalCredentialAdministration>()
                .ReplaceAsync(
                    administrator,
                    DevelopmentOfflineIdentity.AdministratorId,
                    ExternalCredentialProvider.GlassRepairEstimate,
                    expectedCredentialVersion: 0,
                    expectedStaffAccountVersion: staffAccount.Version,
                    FixtureAccount,
                    FixtureSecret,
                    enabled: true,
                    CancellationToken.None);
        }

        /// <summary>
        /// A Case an Engineer may open and edit: past its first hand-off, not
        /// yet Complete, with the vehicle facts a Glass's launch is made of and
        /// a custody root so a retained document confirms rather than waits.
        /// </summary>
        private static async Task<Guid> SeedCaseAsync(IServiceProvider services, string reference = "GLAS31001")
        {
            await using var scope = services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var organizationId = Guid.NewGuid();
            var lineageId = Guid.NewGuid();
            var principalId = Guid.NewGuid();
            var receiptId = Guid.NewGuid();
            var caseId = Guid.NewGuid();
            var actor = DevelopmentOfflineIdentity.AdministratorId.ToString("D");

            context.AddRange(
                new OrganizationEntity { Role = "principal", Id = organizationId, Name = $"Glass's web test {reference}", Version = 0 },
                new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = FixedUtcNow },
                new PrincipalEntity
                {
                    Id = principalId,
                    OrganizationId = organizationId,
                    SequenceLineageId = lineageId,
                    Code = reference,
                    IsActive = true,
                    Version = 0,
                },
                new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "glass-origin.pdf",
                    MediaType = "application/pdf",
                    SourceLength = 1,
                    SourceHash = new string('0', 64),
                    SourceChannel = "manual_upload",
                    ExternalReceiptToken = $"glass:{receiptId:N}",
                    ReceivedAtUtc = FixedUtcNow,
                    ProcessedAtUtc = FixedUtcNow,
                    SourceReaderKey = "glass-web-test",
                    SourceReaderVersion = "1",
                    Version = 0,
                    Decision = "case_created",
                    DecisionReason = "Glass's web test",
                    EvidenceJson = "[]",
                    FieldsJson = "[]",
                    OcrCandidatesJson = "[]",
                },
                new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principalId,
                    SequenceLineageId = lineageId,
                    Year = 2031,
                    Sequence = 1,
                    Reference = reference,
                    Type = "inspection",
                    InitialState = "not_ready",
                    CustodyState = "confirmed",
                    CustodyRootRemoteId = reference,
                    OriginIntakeReceiptId = receiptId,
                    InstructionComplete = true,
                    ImagesComplete = true,
                    CreatedAtUtc = FixedUtcNow,
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid(),
                },
                new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    State = "ReportPreparation",
                    Version = 1,
                    ConcurrencyToken = Guid.NewGuid(),
                },
                new CaseDataSnapshotEntity
                {
                    WorkId = caseId,
                    OriginIntakeReceiptId = receiptId,
                    OriginSourceChannel = "manual_upload",
                    OriginExternalReceiptToken = $"glass:{receiptId:N}",
                    OriginSourceHash = new string('0', 64),
                    OriginReceivedAtUtc = FixedUtcNow,
                    SourceReaderKey = "glass-web-test",
                    SourceReaderVersion = "1",
                    ExtractionPolicyKey = "glass-web-test",
                    ExtractionPolicyVersion = 1,
                    CompletenessPolicyKey = "glass-web-test",
                    CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = true,
                    AcceptedAtUtc = FixedUtcNow,
                });
            await context.SaveChangesAsync();

            foreach (var (name, type, value) in new[]
            {
                (CaseDataFieldNames.VehicleRegistration, CaseDataCodes.Text, GlassProviderFixture.Registration),
                (CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer,
                    GlassProviderFixture.MileageMiles.ToString(CultureInfo.InvariantCulture)),
                (CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, "miles"),
            })
            {
                context.Add(new CaseDataFieldEntity
                {
                    WorkId = caseId,
                    FieldName = name,
                    ValueKind = CaseDataCodes.Confirmed,
                    ValueType = type,
                    Value = value,
                    SourceKind = CaseDataCodes.StaffCorrection,
                    SourceIdentity = actor,
                    SourceLabel = "Glass's web fixture",
                    PolicyKey = CaseDataPolicy.EditPolicyKey,
                    PolicyVersion = CaseDataPolicy.EditPolicyVersion,
                    ConfirmedByActor = actor,
                    ConfirmedAtUtc = FixedUtcNow,
                });
            }

            await context.SaveChangesAsync();
            return caseId;
        }
    }
}
