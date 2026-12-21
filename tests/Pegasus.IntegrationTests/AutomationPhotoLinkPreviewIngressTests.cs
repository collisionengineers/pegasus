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
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using Labels = Pegasus.Web.Presentation.OperatorLabels.PhotoCapture;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The photo link reads of #2875's G7: the directory of standing photo links with
/// the address any member of staff may copy and the QR code of one link asked for,
/// and the standard Photo link wording shown before anything is sent. Neither
/// issues or sends anything.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationPhotoLinkPreviewIngressTests
{
    private const string CasesOnly = "automation.cases";
    private const string CasesAndSend = "automation.cases automation.send";
    private const string NotOffered = "resend is not offered on this link; pegasus_photo_link_get lists the acts it offers.";

    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly ActionActor Administrator = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

    [Fact]
    public async Task StandingLinksAreListedWithTheirAddressAndOneAskedForDrawsItsQrCodeThoughNoneHasStartedAPhotoLink()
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
        var contact = await links.CreateAsync(
            StandingPhotoLinkKind.Contact, organizationId, "7D2A9C3E1B4F", PhotoCaptureMode.Guided,
            liveCameraOnly: false, 14, originalsInBackground: true,
            new(Administrator, "standing:contact", At), CancellationToken.None);
        var website = await links.CreateAsync(
            StandingPhotoLinkKind.Website, null, "private-customers", PhotoCaptureMode.Guided,
            liveCameraOnly: false, 14, originalsInBackground: false,
            new(Administrator, "standing:website", At.AddMinutes(1)), CancellationToken.None);

        // The directory: contacts first, the website link last, a link with no photo link yet listed, no QR code carried.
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
            Assert.Equal(JsonValueKind.Null, first.GetProperty("qrSvg").ValueKind);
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
            Assert.True(last.GetProperty("contactActive").GetBoolean());
            Assert.False(last.GetProperty("originalsInBackground").GetBoolean());
            Assert.Equal(PhotoLinkUrls.StandingUrl(origin, "private-customers"), last.GetProperty("address").GetString());
        }

        // One link asked for: its QR code, drawn from its address.
        using (var one = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_standing_photo_link_list", new { standingLinkId = website.Id })))
        {
            var result = await ReadStructuredContentAsync(one);
            Assert.Equal(1, result.GetProperty("totalCount").GetInt32());
            var link = Assert.Single(result.GetProperty("items").EnumerateArray());
            Assert.Equal(website.Id, link.GetProperty("standingLinkId").GetGuid());
            Assert.Equal(
                PhotoLinkUrls.StandingUrl(origin, "private-customers"),
                link.GetProperty("address").GetString());
            Assert.Equal(
                PhotoLinkQr.Svg(PhotoLinkUrls.StandingUrl(origin, "private-customers")),
                link.GetProperty("qrSvg").GetString());
        }

        // An id that names no link lists nothing, the empty id too: only omission lists the directory.
        var call = 3;
        foreach (var unknown in new[] { Guid.NewGuid(), Guid.Empty })
        {
            using var none = await PostMcpAsync(client, token, ToolCallPayload(call++, "pegasus_standing_photo_link_list", new { standingLinkId = unknown }));
            var result = await ReadStructuredContentAsync(none);
            Assert.Equal(0, result.GetProperty("totalCount").GetInt32());
            Assert.Empty(result.GetProperty("items").EnumerateArray());
        }

        _ = await links.SetPausedAsync(contact.Id, contact.Version, true, new(Administrator, "standing:pause", At.AddMinutes(2)), CancellationToken.None);

        // A paused link starts no photo link; it stays listed.
        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(call++, "pegasus_standing_photo_link_list", new { })))
        {
            var first = (await ReadStructuredContentAsync(listed)).GetProperty("items").EnumerateArray().First();
            Assert.Equal(contact.Id, first.GetProperty("standingLinkId").GetGuid());
            Assert.False(first.GetProperty("startsCaptures").GetBoolean());
            Assert.True(first.GetProperty("paused").GetBoolean());
        }

        // A grant without Cases does not reach the directory.
        var mailOnly = await RequestTokenAsync(client, "automation.mail");
        using (var refused = await PostMcpAsync(client, mailOnly, ToolCallPayload(call++, "pegasus_standing_photo_link_list", new { })))
        {
            await AssertScopeDeniedAsync(refused, CasesOnly);
        }
    }

    [Fact]
    public async Task TheStandardWordingFollowsTheSendAndResendPagesAndNothingIsSent()
    {
        var mail = new AutomationPhotoLinkIngressTests.RecordingMailSend();
        var other = Mailbox("chaser@collisionengineers.example");
        var claims = Mailbox("claims@collisionengineers.example");
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStaffMailSend>();
                services.AddSingleton<IStaffMailSend>(mail);
                services.RemoveAll<IApprovedMailboxStore>();
                // Listed with the Case's default sender second.
                services.AddSingleton<IApprovedMailboxStore>(new AutomationPhotoLinkIngressTests.FixedMailboxes(other, claims));
                services.RemoveAll<IPhotoLinkTextSend>();
                services.AddSingleton<IPhotoLinkTextSend>(new TextAvailable());
            }));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, CasesAndSend);
        var casesOnly = await RequestTokenAsync(client, CasesOnly);
        var rpc = 0;

        await using var scope = mcpFactory.Services.CreateAsyncScope();
        var facts = await scope.ServiceProvider.GetRequiredService<IPhotoCaptureCaseReader>().GetAsync(caseId, CancellationToken.None)
            ?? throw new InvalidOperationException("The seeded case has no photo link facts.");
        var configuration = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowConfiguration>().GetCurrentAsync(CancellationToken.None);
        const string qdos = "QDOS";
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET SendFromMailbox = {claims.Address} WHERE Code = {qdos}");
        }

        // The wording is the send's: a grant without Sending does not reach it.
        using (var refused = await PostMcpAsync(client, casesOnly, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { caseId })))
        {
            await AssertScopeDeniedAsync(refused, "automation.send");
        }

        // A new link for the Case, the customer's name omitted: the Case's claimant is greeted, as the form starts.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { caseId })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.Equal("send", result.GetProperty("action").GetString());
            Assert.Equal("both", result.GetProperty("channel").GetString());
            Assert.True(result.GetProperty("canEmail").GetBoolean());
            Assert.True(result.GetProperty("canText").GetBoolean());
            Assert.Equal(PhotoLinkMail.Subject(facts.NormalizedRegistration), result.GetProperty("subject").GetString());
            var body = result.GetProperty("emailBody").GetString()!;
            Assert.Contains("Hi " + PhotoCaptureText.GreetingName(facts.ClaimantName) + ",", body, StringComparison.Ordinal);
            Assert.Contains(Labels.PhotoLinkPlaceholder, body, StringComparison.Ordinal);
            Assert.DoesNotContain("/c/", body, StringComparison.Ordinal);
            var text = result.GetProperty("textBody").GetString()!;
            Assert.Contains(Labels.PhotoLinkPlaceholder, text, StringComparison.Ordinal);
            Assert.Equal(Labels.PhotoLinkPlaceholder, result.GetProperty("linkPlaceholder").GetString());
            Assert.Equal(
                configuration.PhotoLinkLifetimesOffered,
                result.GetProperty("offeredDays").EnumerateArray().Select(day => day.GetInt32()).ToArray());
            Assert.Equal(configuration.PhotoLinkDefaultLifetimeDays, result.GetProperty("defaultDays").GetInt32());
            Assert.InRange(
                Math.Abs((result.GetProperty("expiresAtUtc").GetDateTimeOffset() - DateTimeOffset.UtcNow.AddDays(configuration.PhotoLinkDefaultLifetimeDays)).TotalMinutes),
                0,
                1);
            // The Case's default sender first, though the mailbox is listed second.
            var senders = result.GetProperty("senders").EnumerateArray().ToArray();
            Assert.Equal(claims.Address, senders[0].GetProperty("address").GetString());
            Assert.True(senders[0].GetProperty("isDefault").GetBoolean());
            Assert.Equal(other.Address, senders[1].GetProperty("address").GetString());
            Assert.False(senders[1].GetProperty("isDefault").GetBoolean());
        }

        // A new name is greeted in place of the Case's claimant, and both is taken as asked.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { caseId, customerName = "Sam Taylor", channel = "both" })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.Equal("both", result.GetProperty("channel").GetString());
            Assert.Contains("Hi Sam,", result.GetProperty("emailBody").GetString(), StringComparison.Ordinal);
        }

        // A link that is not there is refused in so many words.
        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = Guid.NewGuid() })))
        {
            Assert.Contains("The photo link was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }

        Guid addressed;
        DateTimeOffset addressedExpiry;
        using (var issued = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_action", new
        {
            action = "issue", caseId, operationKey = "mcp:preview-issue-addressed", customerName = "Sam Taylor", email = "sam.taylor@example.com"
        })))
        {
            var link = (await ReadStructuredContentAsync(issued)).GetProperty("link");
            addressed = link.GetProperty("captureId").GetGuid();
            addressedExpiry = link.GetProperty("expiresAtUtc").GetDateTimeOffset();
        }

        // The sent link's own wording and expiry, e-mail alone as asked.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = addressed, channel = "email" })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.Equal("resend", result.GetProperty("action").GetString());
            Assert.Equal("email", result.GetProperty("channel").GetString());
            Assert.True(result.GetProperty("canEmail").GetBoolean());
            Assert.Equal(PhotoLinkMail.Subject(facts.NormalizedRegistration), result.GetProperty("subject").GetString());
            Assert.Contains("Hi Sam,", result.GetProperty("emailBody").GetString(), StringComparison.Ordinal);
            Assert.Contains(Labels.PhotoLinkPlaceholder, result.GetProperty("emailBody").GetString(), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("textBody").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("offeredDays").ValueKind);
            Assert.Equal(addressedExpiry, result.GetProperty("expiresAtUtc").GetDateTimeOffset());
        }

        Guid addressless;
        using (var issued = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_action", new
        {
            action = "issue", caseId, operationKey = "mcp:preview-issue-addressless", customerName = "Sam Taylor"
        })))
        {
            addressless = (await ReadStructuredContentAsync(issued)).GetProperty("link").GetProperty("captureId").GetGuid();
        }

        // A link with no e-mail address offers no e-mail, as Resend's page: the text alone.
        using (var previewed = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = addressless })))
        {
            var result = await ReadStructuredContentAsync(previewed);
            Assert.False(result.GetProperty("canEmail").GetBoolean());
            Assert.True(result.GetProperty("canText").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("subject").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("emailBody").ValueKind);
            Assert.Contains(Labels.PhotoLinkPlaceholder, result.GetProperty("textBody").GetString(), StringComparison.Ordinal);
            Assert.Empty(result.GetProperty("senders").EnumerateArray());
        }

        // A capture a standing link started, though it has reached a Case, is not sent again; nor is a cancelled link.
        var captures = scope.ServiceProvider.GetRequiredService<IPhotoCaptureStore>();
        var now = DateTimeOffset.UtcNow;
        var standing = await captures.IssueAsync(
            new NewPhotoCapture(
                Guid.NewGuid(), PhotoCaptureOrigin.StandingForwarded, null, facts.PrincipalOrganizationId, caseId,
                PhotoCaptureDestination.Case, facts.NormalizedRegistration, null, "Sam Taylor", null, "sam.taylor@example.com",
                PhotoCaptureMode.Guided, null, false, true, null, now, now.AddDays(14), null),
            PhotoLinkToken.Digest(PhotoLinkToken.Create().Value), PhotoLinkTokenPurpose.Email, Administrator, "preview:standing-capture", CancellationToken.None);
        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = standing.Capture.Id })))
        {
            Assert.EndsWith(NotOffered, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        using (var cancelled = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_action", new
        {
            action = "cancel", captureId = addressless, operationKey = "mcp:preview-cancel"
        })))
        {
            _ = await ReadStructuredContentAsync(cancelled);
        }

        using (var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", new { captureId = addressless })))
        {
            Assert.EndsWith(NotOffered, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        foreach (var (arguments, refusal) in new (object, string)[]
        {
            (new { caseId, captureId = addressed }, "Give caseId for a new link, or captureId for a link sent from a Case."),
            (new { }, "Give caseId for a new link, or captureId for a link sent from a Case."),
            (new { caseId, channel = "fax" }, "channel must be email, text or both."),
            (new { captureId = addressed, customerName = "Sam Taylor" }, "customerName and days apply to send; resend shows the link's own."),
            (new { caseId, days = 1 }, "days must be one of: 3, 7, 14.")
        })
        {
            using var refused = await PostMcpAsync(client, token, ToolCallPayload(++rpc, "pegasus_photo_link_preview", arguments));
            Assert.Contains(refusal, await RefusalAsync(refused), StringComparison.Ordinal);
        }

        // Nothing was sent, and the only photo links are the two issued and the standing capture.
        Assert.Empty(mail.Commands);
        Assert.Equal(3, await (await factory.DatabaseAsync).ScalarAsync<int>(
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

    /// <summary>An Outgoing mailbox that can send, at the address given.</summary>
    private static ApprovedMailbox Mailbox(string address) => new(
        Guid.NewGuid(),
        address,
        [ApprovedMailboxRouteScope.Outgoing],
        "graph-mailbox",
        "inbox",
        "sent-items",
        IdentityIsBound: true,
        ActivatedAtUtc: At,
        Version: 1,
        Generation: 3);

    /// <summary>A text provider this deployment can send through; a preview never calls it.</summary>
    private sealed class TextAvailable : IPhotoLinkTextSend
    {
        public bool Available => true;

        public Task<PhotoLinkTextOutcome> SendAsync(string recipient, string message, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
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
