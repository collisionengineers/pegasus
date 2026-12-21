using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Maintenance;
using Pegasus.Web.Mcp;
using Pegasus.Web.Presentation;
using Pegasus.Web.PrincipalApi;
using Pegasus.Web.WhatsApp;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ShutdownStatusWebTests
{
    [Fact]
    public async Task ActiveScheduleIsReturnedThroughMaintenanceUntilCeilingOrClear()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var reader = factory.Services.GetRequiredService<ShutdownScheduleReader>();
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.ShutdownSchedule (Slot, ReleaseId, StartsAt, EndsAt) VALUES (1, {id}, DATEADD(minute, -1, SYSUTCDATETIME()), DATEADD(minute, 10, SYSUTCDATETIME()))");
        reader.Invalidate();
        using var active = await client.GetAsync("/maintenance/shutdown-status");
        active.EnsureSuccessStatusCode();
        var body = await active.Content.ReadFromJsonAsync<Status>();
        Assert.NotNull(body);
        Assert.Equal(id, body.Id);
        Assert.False(body.Maintenance);
        Assert.InRange(body.RemainingMilliseconds, 1, 600000);
        Assert.InRange(body.DurationMilliseconds, 659000, 661000);
        Assert.True(body.UntilStartMilliseconds < 0);
        Assert.Equal("no-store", active.Headers.CacheControl?.ToString());

        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.ShutdownSchedule SET StartsAt = DATEADD(second, 75, SYSUTCDATETIME()), EndsAt = DATEADD(second, 135, SYSUTCDATETIME())");
        reader.Invalidate();
        using var leadIn = await client.GetAsync("/maintenance/shutdown-status");
        leadIn.EnsureSuccessStatusCode();
        var upcoming = await leadIn.Content.ReadFromJsonAsync<Status>();
        Assert.NotNull(upcoming);
        Assert.False(upcoming.Maintenance);
        Assert.InRange(upcoming.UntilStartMilliseconds, 1, 75000);
        Assert.InRange(upcoming.DurationMilliseconds, 59000, 61000);

        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.ShutdownSchedule SET StartsAt = DATEADD(minute, -10, SYSUTCDATETIME()), EndsAt = DATEADD(minute, -1, SYSUTCDATETIME())");
        reader.Invalidate();
        using var maintenance = await client.GetAsync("/maintenance/shutdown-status");
        maintenance.EnsureSuccessStatusCode();
        var inMaintenance = await maintenance.Content.ReadFromJsonAsync<Status>();
        Assert.NotNull(inMaintenance);
        Assert.Equal(id, inMaintenance.Id);
        Assert.True(inMaintenance.Maintenance);
        Assert.Equal(0, inMaintenance.RemainingMilliseconds);

        var pastCeilingMinutes = -(ShutdownScheduleReader.SafetyCeilingMinutes + 1);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.ShutdownSchedule SET EndsAt = DATEADD(minute, {pastCeilingMinutes}, SYSUTCDATETIME())");
        reader.Invalidate();
        using var expired = await client.GetAsync("/maintenance/shutdown-status");
        Assert.Equal(HttpStatusCode.NoContent, expired.StatusCode);

        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.ShutdownSchedule SET EndsAt = DATEADD(minute, -1, SYSUTCDATETIME())");
        await db.Database.ExecuteSqlRawAsync("DELETE FROM dbo.ShutdownSchedule");
        reader.Invalidate();
        using var cancelled = await client.GetAsync("/maintenance/shutdown-status");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
    }

    [Fact]
    public async Task MaintenanceGateAnswers200ForStaffAndSignInWhileLeavingMachinePublicAndSmokeSurfacesUntouched()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var reader = factory.Services.GetRequiredService<ShutdownScheduleReader>();
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.ShutdownSchedule (Slot, ReleaseId, StartsAt, EndsAt) VALUES (1, {id}, DATEADD(minute, -10, SYSUTCDATETIME()), DATEADD(minute, -1, SYSUTCDATETIME()))");
        reader.Invalidate();

        // Signed-in staff pages (GET and POST) receive 200 with no-store, the exact
        // operator heading, the signed-in automatic-return sentence, and signed-in polling.
        foreach (var path in new[] { "/", "/Cases", "/PhotoCapture", "/Administration/PhotoLinks", AutomationMcp.AuthorizationEndpointPath })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            var html = await response.Content.ReadAsStringAsync();
            AssertMaintenanceHtml(
                html,
                OperatorLabels.Shell.DownForMaintenanceSignedInMessage,
                OperatorLabels.Shell.DownForMaintenanceSignedOutMessage);
            Assert.Contains("data-maintenance-active", html, StringComparison.Ordinal);
            Assert.Contains("<script src=\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-maintenance-return", html, StringComparison.Ordinal);
        }

        // POST from an open staff form during maintenance is answered with the page
        // too (no partial write) and carries a safe GET return path without handler.
        using (var form = new FormUrlEncodedContent([]))
        using (var post = await client.PostAsync("/Cases/Create?handler=Save&keep=1", form))
        {
            Assert.Equal(HttpStatusCode.OK, post.StatusCode);
            Assert.Equal("no-store", post.Headers.CacheControl?.ToString());
            var html = await post.Content.ReadAsStringAsync();
            AssertMaintenanceHtml(
                html,
                OperatorLabels.Shell.DownForMaintenanceSignedInMessage,
                OperatorLabels.Shell.DownForMaintenanceSignedOutMessage);
            Assert.Contains("data-maintenance-active", html, StringComparison.Ordinal);
            Assert.Contains("data-maintenance-return=\"/Cases/Create?keep=1\"", html, StringComparison.Ordinal);
        }

        // Signed-out GET and POST /Account/SignIn receive the 200 page with the
        // signed-out refresh sentence, NO poll, and NO script.
        using (var signInRequest = new HttpRequestMessage(HttpMethod.Get, "/Account/SignIn"))
        {
            signInRequest.Headers.Add("X-Test-Anonymous", "1");
            using var signIn = await client.SendAsync(signInRequest);
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            Assert.Equal("no-store", signIn.Headers.CacheControl?.ToString());
            var html = await signIn.Content.ReadAsStringAsync();
            AssertMaintenanceHtml(
                html,
                OperatorLabels.Shell.DownForMaintenanceSignedOutMessage,
                OperatorLabels.Shell.DownForMaintenanceSignedInMessage);
            Assert.DoesNotContain("data-maintenance-active", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        }
        using (var signInPostForm = new FormUrlEncodedContent([]))
        using (var signInPostRequest = new HttpRequestMessage(HttpMethod.Post, "/Account/SignIn") { Content = signInPostForm })
        {
            signInPostRequest.Headers.Add("X-Test-Anonymous", "1");
            using var signInPost = await client.SendAsync(signInPostRequest);
            Assert.Equal(HttpStatusCode.OK, signInPost.StatusCode);
            Assert.Equal("no-store", signInPost.Headers.CacheControl?.ToString());
            var html = await signInPost.Content.ReadAsStringAsync();
            AssertMaintenanceHtml(
                html,
                OperatorLabels.Shell.DownForMaintenanceSignedOutMessage,
                OperatorLabels.Shell.DownForMaintenanceSignedInMessage);
            Assert.DoesNotContain("data-maintenance-active", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        }

        // Anonymous /maintenance/shutdown-status during maintenance still answers 401
        // (status-code re-execution must never rewrite it into 200 maintenance HTML).
        using (var anonStatusRequest = new HttpRequestMessage(HttpMethod.Get, "/maintenance/shutdown-status"))
        {
            anonStatusRequest.Headers.Add("X-Test-Anonymous", "1");
            using var anonStatus = await client.SendAsync(anonStatusRequest);
            Assert.Equal(HttpStatusCode.Unauthorized, anonStatus.StatusCode);
            Assert.DoesNotContain("Down for maintenance", await anonStatus.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Anonymous GET /Cases and / still return their 302 redirect to /Account/SignIn
        // (verified by Invoke-ProductionSmoke.ps1 and App Service Always On).
        foreach (var protectedPath in new[] { "/Cases", "/" })
        {
            using var anonRequest = new HttpRequestMessage(HttpMethod.Get, protectedPath);
            anonRequest.Headers.Add("X-Test-Anonymous", "1");
            using var anonResponse = await client.SendAsync(anonRequest);
            Assert.Equal(HttpStatusCode.Redirect, anonResponse.StatusCode);
            Assert.NotNull(anonResponse.Headers.Location);
            Assert.StartsWith("/Account/SignIn", anonResponse.Headers.Location.OriginalString, StringComparison.Ordinal);
        }

        // Untouched surfaces during maintenance.
        using (var live = await client.GetAsync("/health/live"))
        {
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.DoesNotContain("Down for maintenance", await live.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var ready = await client.GetAsync("/health/ready"))
        {
            Assert.DoesNotContain("Down for maintenance", await ready.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var version = await client.GetAsync("/diagnostics/version"))
        {
            Assert.Equal(HttpStatusCode.OK, version.StatusCode);
            Assert.Contains("sourceSha", await version.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var emptyBody = new StringContent(""))
        using (var webhook = await client.PostAsync("/hooks/microsoft-graph/mail?validationToken=smoke-check", emptyBody))
        {
            Assert.Equal(HttpStatusCode.OK, webhook.StatusCode);
            Assert.Equal("smoke-check", await webhook.Content.ReadAsStringAsync());
        }
        using (var principal = await client.GetAsync("/api/principal/cases"))
        {
            Assert.Equal(HttpStatusCode.NotFound, principal.StatusCode);
            Assert.Equal("application/problem+json", principal.Content.Headers.ContentType?.MediaType);
        }
        using (var whatsapp = await client.GetAsync("/api/whatsapp/messages"))
        {
            Assert.Equal(HttpStatusCode.NotFound, whatsapp.StatusCode);
            Assert.Equal("application/problem+json", whatsapp.Content.Headers.ContentType?.MediaType);
        }
        using (var captureLink = await client.GetAsync("/c/unknown-token"))
        {
            Assert.Equal(HttpStatusCode.NotFound, captureLink.StatusCode);
        }
        using (var captureApi = await client.GetAsync("/capture/api/v1/context"))
        {
            Assert.Equal(HttpStatusCode.NotFound, captureApi.StatusCode);
        }
        using (var css = await client.GetAsync("/css/site.css"))
        {
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        }
    }

    [Fact]
    public void AllowThroughPredicateMatchesMachinePublicWebhookAndPollOnly()
    {
        static bool MachineSurface(PathString path) =>
            path.StartsWithSegments("/health")
            || path.StartsWithSegments("/diagnostics")
            || AutomationMcp.IsIngressPath(path)
            || PrincipalApiSurface.IsSurfacePath(path)
            || WhatsAppSurface.IsSurfacePath(path)
            || path.StartsWithSegments("/capture/api");

        foreach (var allowed in new[]
        {
            "/health/live", "/health/ready", "/health/warm", "/diagnostics/version",
            "/mcp", "/connect/token", "/connect/revoke", "/automation/documents/1", "/automation/intake-sources/1",
            "/automation/intake-assets/1",
            "/api/principal/cases", "/api/whatsapp/messages",
            "/c/abc", "/s/slug", "/capture/capture.js", "/capture/api/v1/context",
            "/hooks/microsoft-graph/mail", "/maintenance/shutdown-status"
        })
        {
            Assert.True(MaintenanceGate.IsAllowedDuringMaintenance(allowed, MachineSurface), $"{allowed} must pass through.");
        }

        foreach (var gated in new[]
        {
            "/", "/Cases", "/Account/SignIn", AutomationMcp.AuthorizationEndpointPath,
            "/PhotoCapture", "/Administration/PhotoLinks", "/Upload", "/Inbox"
        })
        {
            Assert.False(MaintenanceGate.IsAllowedDuringMaintenance(gated, MachineSurface), $"{gated} must be gated.");
        }
    }

    [Fact]
    public async Task ErrorAndStatusCodeReplaysPassThroughGateDuringMaintenance()
    {
        var clock = new AdjustableClock(new DateTimeOffset(2026, 12, 14, 2, 0, 0, TimeSpan.Zero));
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = new TestCacheClock(clock) });
        var logger = new CountingLogger<ShutdownScheduleReader>();
        var id = Guid.NewGuid();
        using var reader = new ShutdownScheduleReader(
            _ => Task.FromResult<ShutdownScheduleRow?>(new ShutdownScheduleRow(id, -1000, 60000, -61000)),
            cache,
            clock,
            logger);

        // Status-code replay (/status/503 from a faulting Graph webhook or /status/429 from capture)
        var statusReplay = new DefaultHttpContext();
        statusReplay.Request.Path = "/status/503";
        statusReplay.Features.Set<IStatusCodeReExecuteFeature>(new StatusCodeReExecuteFeature { OriginalPath = "/hooks/microsoft-graph/mail" });
        var statusNextCalled = false;
        await MaintenanceGate.InvokeAsync(
            statusReplay,
            _ => { statusNextCalled = true; return Task.CompletedTask; },
            reader, null!, null!, null!, _ => false);
        Assert.True(statusNextCalled);

        // Exception handler replay (/Error from an unhandled fault on /capture/api or /mcp)
        var errorReplay = new DefaultHttpContext();
        errorReplay.Request.Path = "/Error";
        errorReplay.Features.Set<IExceptionHandlerFeature>(new ExceptionHandlerFeature { Error = new InvalidOperationException("boom"), Path = "/capture/api/v1/items" });
        var errorNextCalled = false;
        await MaintenanceGate.InvokeAsync(
            errorReplay,
            _ => { errorNextCalled = true; return Task.CompletedTask; },
            reader, null!, null!, null!, _ => false);
        Assert.True(errorNextCalled);
    }

    [Fact]
    public void PostReturnUrlPrefersSameOriginRefererAndAvoidsPostOnlyEndpoints()
    {
        var caseId = Guid.NewGuid();
        var withSameOriginReferer = new DefaultHttpContext();
        withSameOriginReferer.Request.Scheme = "https";
        withSameOriginReferer.Request.Host = new HostString("pegasus.example");
        withSameOriginReferer.Request.Path = $"/Cases/{caseId}/Tasks";
        withSameOriginReferer.Request.Headers.Referer = $"https://pegasus.example/Cases/{caseId}?section=tasks&handler=Add";
        Assert.Equal($"/Cases/{caseId}?section=tasks", MaintenanceGate.BuildSafeGetReturnUrl(withSameOriginReferer.Request));

        var withCrossOriginReferer = new DefaultHttpContext();
        withCrossOriginReferer.Request.Scheme = "https";
        withCrossOriginReferer.Request.Host = new HostString("pegasus.example");
        withCrossOriginReferer.Request.Path = $"/Cases/{caseId}/Tasks";
        withCrossOriginReferer.Request.Headers.Referer = "https://other.example/phish";
        Assert.Equal($"/Cases/{caseId}", MaintenanceGate.BuildSafeGetReturnUrl(withCrossOriginReferer.Request));

        var signOut = new DefaultHttpContext();
        signOut.Request.Scheme = "https";
        signOut.Request.Host = new HostString("pegasus.example");
        signOut.Request.Path = "/Account/SignOut";
        Assert.Equal("/", MaintenanceGate.BuildSafeGetReturnUrl(signOut.Request));
    }

    [Fact]
    public async Task ConcurrentRefreshOnExpiredCacheMakesOneBackingRead()
    {
        var clock = new AdjustableClock(new DateTimeOffset(2026, 12, 14, 2, 0, 0, TimeSpan.Zero));
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = new TestCacheClock(clock) });
        var logger = new CountingLogger<ShutdownScheduleReader>();
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new ShutdownScheduleReader(
            async ct =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(ct);
                }
                return null;
            },
            cache,
            clock,
            logger);

        var first = reader.ReadAsync(CancellationToken.None);
        await started.Task;
        var others = Enumerable.Range(0, 4).Select(_ => reader.ReadAsync(CancellationToken.None)).ToArray();
        release.SetResult();
        Task<ShutdownSnapshot>[] all = [first, .. others];
        var results = await Task.WhenAll(all);

        Assert.Equal(1, calls);
        Assert.All(results, r => Assert.Equal(ShutdownPhase.None, r.Phase));
    }

    [Fact]
    public async Task ReaderCachesForFiveSecondsAndFailsOpenLoggingOnce()
    {
        var clock = new AdjustableClock(new DateTimeOffset(2026, 12, 14, 2, 0, 0, TimeSpan.Zero));
        using var cache = new MemoryCache(new MemoryCacheOptions
        {
            Clock = new TestCacheClock(clock)
        });
        var logger = new CountingLogger<ShutdownScheduleReader>();
        var calls = 0;
        var mode = "empty";
        var id = Guid.NewGuid();
        using var reader = new ShutdownScheduleReader(
            async ct =>
            {
                Interlocked.Increment(ref calls);
                if (mode == "throw")
                {
                    throw new InvalidOperationException("SQL unavailable");
                }
                if (mode == "timeout")
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                if (mode == "maintenance")
                {
                    return new ShutdownScheduleRow(id, -1000, 60000, -61000);
                }
                return null;
            },
            cache,
            clock,
            logger);

        // Multiple reads within 5 seconds hit the backing store only once.
        Assert.Equal(ShutdownPhase.None, (await reader.ReadAsync(CancellationToken.None)).Phase);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(ShutdownPhase.None, (await reader.ReadAsync(CancellationToken.None)).Phase);
        Assert.Equal(1, calls);

        // Advancing past 5 seconds refreshes the cache.
        mode = "maintenance";
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ShutdownPhase.Maintenance, (await reader.ReadAsync(CancellationToken.None)).Phase);
        Assert.Equal(2, calls);

        // Failure fails open, logs once without passing an Exception object, and lets the gate pass through.
        mode = "throw";
        clock.Advance(TimeSpan.FromSeconds(6));
        var firstFailure = await reader.ReadAsync(CancellationToken.None);
        Assert.Equal(ShutdownPhase.Unavailable, firstFailure.Phase);
        Assert.Equal(1, logger.WarningCount);
        Assert.Equal(0, logger.ExceptionCount);

        clock.Advance(TimeSpan.FromSeconds(6));
        var secondFailure = await reader.ReadAsync(CancellationToken.None);
        Assert.Equal(ShutdownPhase.Unavailable, secondFailure.Phase);
        Assert.Equal(1, logger.WarningCount);

        var nextCalled = false;
        var http = new DefaultHttpContext();
        http.Request.Path = "/Cases";
        await MaintenanceGate.InvokeAsync(
            http,
            _ => { nextCalled = true; return Task.CompletedTask; },
            reader,
            null!,
            null!,
            null!,
            _ => false);
        Assert.True(nextCalled);

        // Recovery resets the log-once guard so a later outage (including a read timeout) logs once again.
        mode = "empty";
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(ShutdownPhase.None, (await reader.ReadAsync(CancellationToken.None)).Phase);
        mode = "timeout";
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(ShutdownPhase.Unavailable, (await reader.ReadAsync(CancellationToken.None)).Phase);
        Assert.Equal(2, logger.WarningCount);
        Assert.Equal(0, logger.ExceptionCount);
    }

    [Fact]
    public void BuildSafeGetReturnUrlRejectsOffOriginAndProtocolRelativePaths()
    {
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl(null));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl(""));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("//evil.example/x"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("/\\evil.example/x"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("https://evil.example/x"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("javascript:alert(1)"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("/Cases/1\r\nLocation: https://evil.example"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("/"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("/#top"));
        Assert.Equal("/", MaintenanceGate.SanitizeLocalReturnUrl("#only"));
        Assert.Equal("/Cases/123?tab=files", MaintenanceGate.SanitizeLocalReturnUrl("/Cases/123?tab=files#valuation"));
        Assert.Equal("/Cases/123?tab=files", MaintenanceGate.SanitizeLocalReturnUrl("/Cases/123?tab=files"));

        var craftedPath = new DefaultHttpContext();
        craftedPath.Request.Scheme = "https";
        craftedPath.Request.Host = new HostString("pegasus.test");
        craftedPath.Request.Path = new PathString("//evil.example/x");
        craftedPath.Request.QueryString = new QueryString("?q=1");
        Assert.Equal("/", MaintenanceGate.BuildSafeGetReturnUrl(craftedPath.Request));

        var craftedReferer = new DefaultHttpContext();
        craftedReferer.Request.Scheme = "https";
        craftedReferer.Request.Host = new HostString("pegasus.test");
        craftedReferer.Request.Path = new PathString("/Cases/42");
        craftedReferer.Request.Headers.Referer = "https://pegasus.test//evil.example/x";
        Assert.Equal("/Cases/42", MaintenanceGate.BuildSafeGetReturnUrl(craftedReferer.Request));

        var craftedRefererOnPostOnly = new DefaultHttpContext();
        craftedRefererOnPostOnly.Request.Scheme = "https";
        craftedRefererOnPostOnly.Request.Host = new HostString("pegasus.test");
        craftedRefererOnPostOnly.Request.Path = new PathString("//evil.example/x");
        craftedRefererOnPostOnly.Request.Headers.Referer = "https://pegasus.test//evil.example/y";
        Assert.Equal("/", MaintenanceGate.BuildSafeGetReturnUrl(craftedRefererOnPostOnly.Request));
    }

    [Fact]
    public async Task AnonymousPollReturnsUnauthorizedWithoutRedirect()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "1");
        using var response = await client.GetAsync("/maintenance/shutdown-status");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task PollCannotRenewTheSlidingCookie()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var http = new DefaultHttpContext();
        http.Request.Path = "/maintenance/shutdown-status";
        var scheme = new AuthenticationScheme(IdentityConstants.ApplicationScheme, null, typeof(CookieAuthenticationHandler));
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity()), IdentityConstants.ApplicationScheme);
        var check = new CookieSlidingExpirationContext(http, scheme, options, ticket, TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(10)) { ShouldRenew = true };
        await options.Events.CheckSlidingExpiration(check);
        Assert.False(check.ShouldRenew);
        http.Request.Path = "/";
        check.ShouldRenew = true;
        await options.Events.CheckSlidingExpiration(check);
        Assert.True(check.ShouldRenew);
    }

    private static void AssertMaintenanceHtml(string html, string expectedMessage, string unexpectedMessage)
    {
        Assert.Contains("<title>Down for maintenance · Pegasus</title>", html, StringComparison.Ordinal);
        Assert.Contains("class=\"external-shell external-shell--maintenance\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"auth-card auth-card--maintenance\" role=\"status\" aria-live=\"polite\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"maintenance-emblem\" aria-hidden=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"maintenance-icon\"", html, StringComparison.Ordinal);
        Assert.Contains(MaintenanceGate.WrenchIconPath, html, StringComparison.Ordinal);
        Assert.Contains("<h1>Down for maintenance</h1>", html, StringComparison.Ordinal);
        Assert.Contains($"<p class=\"maintenance-message\">{expectedMessage}</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(unexpectedMessage, html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"maintenance-bar\" aria-hidden=\"true\"></div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("lucide-sprite.svg", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<style", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=\"", html, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Status(Guid Id, long RemainingMilliseconds, long DurationMilliseconds, long UntilStartMilliseconds, bool Maintenance);

    private sealed class AdjustableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current += delta;
    }

    private sealed class TestCacheClock(TimeProvider timeProvider) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    }

    private sealed class CountingLogger<T> : ILogger<T>
    {
        public int WarningCount { get; private set; }
        public int ExceptionCount { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                WarningCount++;
            }
            if (exception is not null)
            {
                ExceptionCount++;
            }
        }
    }
}
