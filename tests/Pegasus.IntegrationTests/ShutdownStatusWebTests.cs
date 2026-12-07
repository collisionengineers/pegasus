using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class ShutdownStatusWebTests
{
    [Fact]
    public async Task ActiveScheduleIsReturnedAndExpiredOrCancelledScheduleIsNot()
    {
        using var factory = new IntakeWebApplicationFactory(useIntegrationTestAuthentication: true);
        using var client = IntakeWebDriver.CreateClient(factory);
        await using var scope = factory.Services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.ShutdownSchedule (Slot, ReleaseId, StartsAt, EndsAt) VALUES (1, {id}, DATEADD(minute, -1, SYSUTCDATETIME()), DATEADD(minute, 10, SYSUTCDATETIME()))");
        using var active = await client.GetAsync("/maintenance/shutdown-status");
        active.EnsureSuccessStatusCode();
        var body = await active.Content.ReadFromJsonAsync<Status>();
        Assert.NotNull(body);
        Assert.Equal(id, body.Id);
        Assert.InRange(body.RemainingMilliseconds, 1, 600000);
        Assert.InRange(body.DurationMilliseconds, 659000, 661000);
        Assert.True(body.UntilStartMilliseconds < 0);
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.ShutdownSchedule SET StartsAt = DATEADD(second, 75, SYSUTCDATETIME()), EndsAt = DATEADD(second, 135, SYSUTCDATETIME())");
        using var leadIn = await client.GetAsync("/maintenance/shutdown-status");
        leadIn.EnsureSuccessStatusCode();
        var upcoming = await leadIn.Content.ReadFromJsonAsync<Status>();
        Assert.NotNull(upcoming);
        Assert.InRange(upcoming.UntilStartMilliseconds, 1, 75000);
        Assert.InRange(upcoming.DurationMilliseconds, 59000, 61000);
        Assert.Equal("no-store", active.Headers.CacheControl?.ToString());
        await db.Database.ExecuteSqlRawAsync("UPDATE dbo.ShutdownSchedule SET EndsAt = DATEADD(hour, -5, SYSUTCDATETIME())");
        using var expired = await client.GetAsync("/maintenance/shutdown-status");
        Assert.Equal(HttpStatusCode.NoContent, expired.StatusCode);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM dbo.ShutdownSchedule");
        using var cancelled = await client.GetAsync("/maintenance/shutdown-status");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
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

    private sealed record Status(Guid Id, long RemainingMilliseconds, long DurationMilliseconds, long UntilStartMilliseconds);
}
