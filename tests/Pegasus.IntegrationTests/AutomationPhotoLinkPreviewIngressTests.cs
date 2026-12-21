using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Pages.PhotoCapture;
using Pegasus.Web.PhotoCapture;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using Labels = Pegasus.Web.Presentation.OperatorLabels.PhotoCapture;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The photo link reads of #2875's G7: the directory of standing photo links with
/// the address and QR code any member of staff may copy, and the standard Photo
/// link wording shown before anything is sent. Neither issues or sends anything.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationPhotoLinkPreviewIngressTests
{
    private const string CasesOnly = "automation.cases";
    private const string CasesAndSend = "automation.cases automation.send";

    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task StandingLinksAreListedWithTheirAddressAndQrCodeThoughNoneHasStartedAPhotoLink()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesOnly);

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var links = scope.ServiceProvider.GetRequiredService<IStandingPhotoLinkStore>();
        var origin = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PhotoCaptureOptions>>().Value.PublicOrigin;
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var organizationId = await db.Principals.AsNoTracking()
            .Where(principal => principal.Code == "QDOS")
            .Select(principal => principal.OrganizationId)
            .SingleAsync();
        var administrator = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var contact = await links.CreateAsync(
            StandingPhotoLinkKind.Contact, organizationId, "7D2A9C3E1B4F", PhotoCaptureMode.Guided,
            liveCameraOnly: false, 14, originalsInBackground: true,
            new(administrator, "standing:contact", At), CancellationToken.None);
        var website = await links.CreateAsync(
            StandingPhotoLinkKind.Website, null, "private-customers", PhotoCaptureMode.Guided,
            liveCameraOnly: false, 14, originalsInBackground: false,
            new(administrator, "standing:website", At.AddMinutes(1)), CancellationToken.None);

        // Contacts first, the website link last; a link with no photo link yet is listed.
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_standing_photo_link_list", new { })))
        {
            var result = await ReadStructuredContentAsync(listed);
            Assert.Equal(2, result.GetProperty("totalCount").GetInt32());
            var items = result.GetProperty("items").EnumerateArray().ToArray();
            var first = items[0];
            Assert.Equal(contact.Id, first.GetProperty("standingLinkId").GetGuid());
            Assert.Equal(nameof(StandingPhotoLinkKind.Contact), first.GetProperty("kind").GetString());
            Assert.False(string.IsNullOrWhiteSpace(first.GetProperty("contact").GetString()));
            Assert.Equal("7D2A9C3E1B4F", first.GetProperty("slug").GetString());
            Assert.Equal(PhotoLinkUrls.StandingUrl(origin, "7D2A9C3E1B4F"), first.GetProperty("address").GetString());
            Assert.StartsWith("<svg", first.GetProperty("qrSvg").GetString(), StringComparison.Ordinal);
            Assert.True(first.GetProperty("startsCaptures").GetBoolean());
            Assert.False(first.GetProperty("paused").GetBoolean());
            Assert.True(first.GetProperty("contactActive").GetBoolean());
            Assert.Equal(nameof(PhotoCaptureMode.Guided), first.GetProperty("forwardedMode").GetString());
            Assert.Equal(14, first.GetProperty("linkLifetimeDays").GetInt32());
            Assert.True(first.GetProperty("originalsInBackground").GetBoolean());
            Assert.False(first.GetProperty("liveCameraOnly").GetBoolean());
            Assert.Equal(0, first.GetProperty("submissions").GetInt32());
            var last = items[1];
            Assert.Equal(website.Id, last.GetProperty("standingLinkId").GetGuid());
            Assert.Equal(nameof(StandingPhotoLinkKind.Website), last.GetProperty("kind").GetString());
            Assert.Equal(JsonValueKind.Null, last.GetProperty("contact").ValueKind);
            Assert.Equal(PhotoLinkUrls.StandingUrl(origin, "private-customers"), last.GetProperty("address").GetString());
        }

        _ = await links.SetPausedAsync(contact.Id, contact.Version, true, new(administrator, "standing:pause", At.AddMinutes(2)), CancellationToken.None);

        // A paused link starts no photo link; it stays listed.
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_standing_photo_link_list", new { })))
        {
            var first = (await ReadStructuredContentAsync(listed)).GetProperty("items").EnumerateArray().First();
            Assert.Equal(contact.Id, first.GetProperty("standingLinkId").GetGuid());
            Assert.False(first.GetProperty("startsCaptures").GetBoolean());
            Assert.True(first.GetProperty("paused").GetBoolean());
        }

        // A grant without Cases does not reach the directory.
        var mailOnly = await RequestTokenAsync(client, "automation.mail");
        using (var refused = await PostMcpAsync(client, mailOnly, ToolCallPayload(3, "pegasus_standing_photo_link_list", new { })))
        {
            await AssertScopeDeniedAsync(refused, CasesOnly);
        }
    }

    [Fact]
    public async Task TheStandardWordingIsShownForACaseAndASentLinkAndNothingIsSent()
    {
        var mail = new AutomationPhotoLinkIngressTests.RecordingMailSend();
        var mailbox = AutomationPhotoLinkIngressTests.OutgoingMailbox();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(mail);
                services.RemoveAll<IApprovedMailboxStore>();
                services.AddSingleton<IApprovedMailboxStore>(new AutomationPhotoLinkIngressTests.FixedMailboxes(mailbox));
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);
        var casesOnly = await RequestTokenAsync(client, CasesOnly);
        var rpc = 0;

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var facts = await scope.ServiceProvider.GetRequiredService<IPhotoCaptureCaseReader>().GetAsync(caseId, CancellationToken.None)
            ?? throw new InvalidOperationException("The seeded case has no photo link facts.");
        var lifetime = (await scope.ServiceProvider.GetRequiredService<ICaseWorkflowConfiguration>().GetCurrentAsync(CancellationToken.None)).PhotoLinkDefaultLifetimeDays;

        // The wording is the send's: a grant without Sending does not reach it.
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { caseId })))
        {
            await AssertScopeDeniedAsync(refused, "automation.send");
        }

        // A new link for the Case: name, registration, Principal and expiry filled, the link kept in place.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { caseId, customerName = "Sam Taylor" })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.Equal("send", result.GetProperty("action").GetString());
            Assert.Equal("both", result.GetProperty("channel").GetString());
            Assert.True(result.GetProperty("canEmail").GetBoolean());
            Assert.False(result.GetProperty("canText").GetBoolean());
            Assert.Equal(PhotoLinkMail.Subject(facts.NormalizedRegistration), result.GetProperty("subject").GetString());
            var body = result.GetProperty("emailBody").GetString()!;
            Assert.Contains("Hi Sam", body, StringComparison.Ordinal);
            Assert.Contains(Labels.PhotoLinkPlaceholder, body, StringComparison.Ordinal);
            Assert.DoesNotContain("/c/", body, StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("textBody").ValueKind);
            Assert.Equal(Labels.PhotoLinkPlaceholder, result.GetProperty("linkPlaceholder").GetString());
            Assert.InRange(
                Math.Abs((result.GetProperty("expiresAtUtc").GetDateTimeOffset() - DateTimeOffset.UtcNow.AddDays(lifetime)).TotalMinutes),
                0,
                1);
            var sender = Assert.Single(result.GetProperty("senders").EnumerateArray());
            Assert.Equal(mailbox.Address, sender.GetProperty("address").GetString());
            Assert.True(sender.GetProperty("isDefault").GetBoolean());
        }

        // A link that is not there, or is not a Case's, is refused in so many words.
        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = Guid.NewGuid() })))
        {
            Assert.Contains("The photo link was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }

        Guid captureId;
        DateTimeOffset expires;
        using (var issued = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_action", new
        {
            action = "issue", caseId, operationKey = "mcp:preview-issue", customerName = "Sam Taylor"
        })))
        {
            var link = (await ReadStructuredContentAsync(issued)).GetProperty("link");
            captureId = link.GetProperty("captureId").GetGuid();
            expires = link.GetProperty("expiresAtUtc").GetDateTimeOffset();
        }

        // The sent link's own wording, e-mail alone as asked.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId, channel = "email" })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.Equal("resend", result.GetProperty("action").GetString());
            Assert.Equal("email", result.GetProperty("channel").GetString());
            Assert.Equal(PhotoLinkMail.Subject(facts.NormalizedRegistration), result.GetProperty("subject").GetString());
            Assert.Contains(Labels.PhotoLinkPlaceholder, result.GetProperty("emailBody").GetString(), StringComparison.Ordinal);
            Assert.Equal(expires, result.GetProperty("expiresAtUtc").GetDateTimeOffset());
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { caseId, captureId }, "Give caseId for a new link, or captureId for a link sent from a Case."),
            (new { }, "Give caseId for a new link, or captureId for a link sent from a Case."),
            (new { caseId, channel = "fax" }, "channel must be email or text."),
            (new { captureId, customerName = "Sam Taylor" }, "customerName and days apply to send; resend shows the link's own."),
            (new { caseId, days = 1 }, "days must be one of:")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        // Nothing was sent, and the only photo link is the one issue made.
        Assert.Empty(mail.Commands);
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM PhotoCaptures WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task WithTheFeatureOffBothToolsRefuseBeforeReading()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var off = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
        {
            builder.UseSetting(PhotoCaptureSurface.FeatureFlag, "false");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { [PhotoCaptureSurface.PublicOriginKey] = null }));
        });
        using var client = off.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);

        // The page's address cannot be written without an origin, so nothing of the surface is composed.
        foreach (var tool in new[] { "pegasus_standing_photo_link_list", "pegasus_photo_link_preview" })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(1, tool, new { }));
            Assert.Contains("Photo capture is unavailable in this runtime.", await RefusalAsync(refused), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A refused call's own words, decoded.
    /// </summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response)
    {
        using var document = await ReadJsonRpcAsync(response);
        var result = document.RootElement.GetProperty("result");
        Assert.True(
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            "Expected a refused tool call: " + result);
        return string.Join(
            ' ',
            result.GetProperty("content").EnumerateArray()
                .Select(block => block.TryGetProperty("text", out var text) ? text.GetString() : null)
                .OfType<string>());
    }
}
