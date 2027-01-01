using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Stage 2 P6a contract for <c>/WhatsApp</c>, <c>/WhatsApp/Media/{id}</c>,
/// the shell rail &amp; command palette, and the Case <c>Files → WhatsApp · N</c> tab
/// (both standard and Triage Cases).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppPagesWebTests
{
    private const string BusinessChatJid = "447700900401@s.whatsapp.net";
    private const string PrivateChatJid = "447700900402@s.whatsapp.net";
    private static readonly DateTimeOffset At = IntakeWebApplicationFactory.FixedUtcNow;
    private static readonly string[] ColleagueOwnPhones = ["+447700900555"];
    private static readonly byte[] SampleThumbnailJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    [Fact]
    public async Task WhenUnconfiguredWhatsAppRoutesReturn404AndShellItemsAreAbsent()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid realCaseId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var created = await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(actor, "wa-unconfigured-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-0", VehicleRegistration: "AB12CDE")),
                CancellationToken.None);
            realCaseId = created.CaseId;
        }

        using var home = await client.GetAsync("/");
        home.EnsureSuccessStatusCode();
        var homeHtml = await home.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-nav-whatsapp", homeHtml, StringComparison.Ordinal);

        using var commandDialog = await client.GetAsync("/Notifications?handler=ShellDialog&name=command");
        commandDialog.EnsureSuccessStatusCode();
        var commandHtml = await commandDialog.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-command-whatsapp", commandHtml, StringComparison.Ordinal);

        using var integrationsPage = await client.GetAsync("/Administration/Integrations");
        integrationsPage.EnsureSuccessStatusCode();
        var integrationsHtml = await integrationsPage.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-integrations-whatsapp", integrationsHtml, StringComparison.Ordinal);

        using var waPage = await client.GetAsync("/WhatsApp");
        Assert.Equal(HttpStatusCode.NotFound, waPage.StatusCode);

        using var landing = await client.GetAsync("/WhatsApp/Overview");
        Assert.Equal(HttpStatusCode.NotFound, landing.StatusCode);

        using var media = await client.GetAsync($"/WhatsApp/Media/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, media.StatusCode);

        using var caseTab = await client.GetAsync($"/Cases/{realCaseId:D}?handler=WhatsAppTab");
        Assert.Equal(HttpStatusCode.NotFound, caseTab.StatusCode);
    }

    [Fact]
    public async Task StaleStoreReasonAppearsOnIntegrationsHealthAndWhatsApp()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            await bridge.RecordAsync("alex",
                new WhatsAppBridgeHealthReport("OFFICE-PC", true, 2, 1, 0, 0, 0, null, false, At.AddDays(-7), 1),
                batchAccepted: true, At, CancellationToken.None);
        }
        using var integrations = await client.GetAsync("/Administration/Integrations");
        integrations.EnsureSuccessStatusCode();
        Assert.Contains("WhatsApp store not updating", await integrations.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var health = await client.GetAsync("/Administration/Health");
        health.EnsureSuccessStatusCode();
        Assert.Contains("WhatsApp store not updating", await health.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var viewer = await client.GetAsync("/WhatsApp");
        viewer.EnsureSuccessStatusCode();
        Assert.Contains("WhatsApp store not updating", await viewer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenConfiguredWhatsAppPageExcludesPrivateByDefaultAndSupportsAllCategoriesAndChatSkip()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token");
            builder.UseSetting("WhatsApp:Readers:office2:Token", "test-whatsapp-pages-token-2");
        });
        using var client = IntakeWebDriver.CreateClient(factory);

        await SeedChatsAsync(factory.Services);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var bridge = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            await bridge.RecordAsync(
                "alex",
                new WhatsAppBridgeHealthReport("OFFICE-PC", true, 2, 1, 0, 0, 0, null, false, null, 1),
                batchAccepted: false,
                At,
                CancellationToken.None);
        }

        using var defaultPage = await client.GetAsync("/WhatsApp");
        defaultPage.EnsureSuccessStatusCode();
        var defaultHtml = await defaultPage.Content.ReadAsStringAsync();

        var currentLink = Assert.Single(Regex.Matches(defaultHtml, @"<a\b[^>]*class=""nav-link""[^>]*>"), link =>
            link.Value.Contains("aria-current=\"page\"", StringComparison.Ordinal)).Value;
        Assert.Contains("data-nav-whatsapp", currentLink, StringComparison.Ordinal);
        Assert.Contains("href=\"/WhatsApp/Overview\"", currentLink, StringComparison.Ordinal);
        Assert.Contains("<p class=\"eyebrow\">WhatsApp</p>", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("<h1>Chats</h1>", defaultHtml, StringComparison.Ordinal);
        Assert.Matches(@"<a\b(?=[^>]*data-wa-back)(?=[^>]*href=""/WhatsApp/Overview"")[^>]*>[\s\S]*?<span>Back to WhatsApp</span>", defaultHtml);
        Assert.DoesNotContain("Back to Integrations", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("data-whatsapp-workbench", defaultHtml, StringComparison.Ordinal);
        Assert.Contains("Current &#xB7; Last report", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("kept 14 days", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Messages with no Case link kept", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Business (default)", defaultHtml, StringComparison.Ordinal);
        var categorySelect = Regex.Match(
            defaultHtml,
            """<select id="wa-category-select".*?</select>""",
            RegexOptions.Singleline).Value;
        Assert.Single(Regex.Matches(categorySelect, ">Business</option>"));
        Assert.Contains("Oakwood Repairs", defaultHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Family Chat", defaultHtml, StringComparison.Ordinal);

        using var commandDialog = await client.GetAsync("/Notifications?handler=ShellDialog&name=command");
        commandDialog.EnsureSuccessStatusCode();
        var commandHtml = await commandDialog.Content.ReadAsStringAsync();
        Assert.Contains("data-command-whatsapp", commandHtml, StringComparison.Ordinal);

        using var integrationsPage = await client.GetAsync("/Administration/Integrations");
        integrationsPage.EnsureSuccessStatusCode();
        var integrationsHtml = await integrationsPage.Content.ReadAsStringAsync();
        Assert.Contains("data-integrations-whatsapp", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("data-integrations-whatsapp-open", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("data-integrations-whatsapp-reader=\"alex\"", integrationsHtml, StringComparison.Ordinal);
        Assert.Contains("alex (OFFICE-PC)", integrationsHtml, StringComparison.Ordinal);
        var alexRow = Regex.Match(
            integrationsHtml,
            """<tr data-integrations-whatsapp-reader="alex">.*?</tr>""",
            RegexOptions.Singleline).Value;
        Assert.Contains(OperatorLabels.OfficeTime(At, "Not recorded"), alexRow, StringComparison.Ordinal);
        Assert.DoesNotContain("Not recorded", alexRow, StringComparison.Ordinal);
        Assert.Contains("data-integrations-whatsapp-reader=\"office2\"", integrationsHtml, StringComparison.Ordinal);
        var office2Row = Regex.Match(
            integrationsHtml,
            """<tr data-integrations-whatsapp-reader="office2">.*?</tr>""",
            RegexOptions.Singleline).Value;
        Assert.Contains("Not recorded", office2Row, StringComparison.Ordinal);
        Assert.Contains("No recorded activity", integrationsHtml, StringComparison.Ordinal);
        Assert.Matches(@"<a\b(?=[^>]*data-integrations-whatsapp-open)(?=[^>]*href=""/WhatsApp/Overview"")", integrationsHtml);
        Assert.Contains("Current &#xB7; Last report", integrationsHtml, StringComparison.Ordinal);

        using var healthPage = await client.GetAsync("/Administration/Health");
        healthPage.EnsureSuccessStatusCode();
        var healthHtml = await healthPage.Content.ReadAsStringAsync();
        Assert.Contains("WhatsApp &#xB7; alex (OFFICE-PC)", healthHtml, StringComparison.Ordinal);
        Assert.Contains("WhatsApp &#xB7; office2", healthHtml, StringComparison.Ordinal);

        using var allPage = await client.GetAsync($"/WhatsApp?category={WhatsAppAuditCategories.All}");
        allPage.EnsureSuccessStatusCode();
        var allHtml = await allPage.Content.ReadAsStringAsync();
        Assert.Contains("Oakwood Repairs", allHtml, StringComparison.Ordinal);
        Assert.Contains("Family Chat", allHtml, StringComparison.Ordinal);

        using var paged = await client.GetAsync($"/WhatsApp?category={WhatsAppAuditCategories.All}&chatSkip=1");
        paged.EnsureSuccessStatusCode();
        var pagedHtml = await paged.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-chat-pager", pagedHtml, StringComparison.Ordinal);
        Assert.Contains(">Previous</a>", pagedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChatsCategoryIsSetFromItsManageMenuByAnyMemberOfStaffAndAPrivateChatLeavesTheList()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        await SeedChatsAsync(factory.Services);

        async Task<(Guid Id, string? Category, long Version)> ChatAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().AsNoTracking().SingleAsync(item => item.ChatJid == BusinessChatJid);
            return (chat.Id, chat.AuditSeedCategory, chat.Version);
        }

        async Task<int> HistoryAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            return await context.ActionHistory.CountAsync(item => item.EventKind == "whatsapp_chat_category_set");
        }

        async Task AssertChatAsync(string? category, long expectedVersion)
        {
            var chat = await ChatAsync();
            Assert.Equal(category, chat.Category);
            Assert.Equal(expectedVersion, chat.Version);
        }

        static FormUrlEncodedContent Form(string token, Guid chatId, string? category, long version, string key)
        {
            var fields = new List<KeyValuePair<string, string>>
            {
                new("__RequestVerificationToken", token),
                new("chatId", chatId.ToString("D")),
                new("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new("operationKey", key)
            };
            if (category is not null)
            {
                fields.Add(new("chatCategory", category));
            }

            return new FormUrlEncodedContent(fields);
        }

        var (chatId, seeded, version) = await ChatAsync();
        Assert.Null(seeded);

        // A chat with no category reads as Business, and the chat offers the three a chat can have.
        using var initial = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        initial.EnsureSuccessStatusCode();
        var initialHtml = await initial.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-chat-category-form", initialHtml, StringComparison.Ordinal);
        var select = Regex.Match(
            initialHtml,
            """<select id="wa-chat-category-select".*?</select>""",
            RegexOptions.Singleline).Value;
        Assert.Equal(3, Regex.Matches(select, "<option ").Count);
        Assert.Matches(@"<option value=""Business"" selected=""selected"">Business</option>", select);
        Assert.Contains(">CE internal</option>", select, StringComparison.Ordinal);
        Assert.Contains(">Private</option>", select, StringComparison.Ordinal);
        Assert.DoesNotContain("All categories", select, StringComparison.Ordinal);

        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var notACategory = await client.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(token, chatId, WhatsAppAuditCategories.All, version, "wa-category-all"));
        Assert.Equal(HttpStatusCode.BadRequest, notACategory.StatusCode);
        using var missing = await client.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(token, chatId, null, version, "wa-category-missing"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        await AssertChatAsync(null, version);

        using var made = await client.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(token, chatId, WhatsAppAuditCategories.Private, version, "wa-category-1"));
        Assert.Equal(HttpStatusCode.Redirect, made.StatusCode);
        await AssertChatAsync(WhatsAppAuditCategories.Private, version + 1);
        Assert.Equal(1, await HistoryAsync());

        // The chat stays open with its notice and its new category; the list no longer shows it.
        using var after = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        after.EnsureSuccessStatusCode();
        var afterHtml = await after.Content.ReadAsStringAsync();
        Assert.Contains(OperatorLabels.WhatsApp.CategorySaved, afterHtml, StringComparison.Ordinal);
        Assert.Matches(
            @"<option value=""Private"" selected=""selected"">Private</option>",
            Regex.Match(afterHtml, """<select id="wa-chat-category-select".*?</select>""", RegexOptions.Singleline).Value);
        using var defaultList = await client.GetAsync("/WhatsApp");
        defaultList.EnsureSuccessStatusCode();
        Assert.DoesNotContain("Oakwood Repairs", await defaultList.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var privateList = await client.GetAsync($"/WhatsApp?category={WhatsAppAuditCategories.Private}");
        privateList.EnsureSuccessStatusCode();
        Assert.Contains("Oakwood Repairs", await privateList.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The same form sent twice changes nothing more; an older version is refused in the page's own words.
        using var again = await client.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(token, chatId, WhatsAppAuditCategories.Private, version, "wa-category-1"));
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        await AssertChatAsync(WhatsAppAuditCategories.Private, version + 1);
        Assert.Equal(1, await HistoryAsync());
        using var stale = await client.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(token, chatId, WhatsAppAuditCategories.Business, version, "wa-category-stale"));
        Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        using var afterStale = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        Assert.Contains(
            "Another change was saved first. Refresh and try again.",
            WebUtility.HtmlDecode(await afterStale.Content.ReadAsStringAsync()),
            StringComparison.Ordinal);
        await AssertChatAsync(WhatsAppAuditCategories.Private, version + 1);

        // An Engineer has the same control, without the Administrator's File collection.
        using var engFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme));
        });
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-category-engineer", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        }
        using var engClient = await SignInAsync(engFactory, "wa-category-engineer", "Password-1");
        using var engPage = await engClient.GetAsync($"/WhatsApp?chatId={chatId:D}");
        engPage.EnsureSuccessStatusCode();
        var engHtml = await engPage.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-chat-category-form", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-file-collection-form", engHtml, StringComparison.Ordinal);
        var engToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(engClient);
        using var engSet = await engClient.PostAsync(
            "/WhatsApp?handler=SetCategory", Form(engToken, chatId, WhatsAppAuditCategories.Business, version + 1, "wa-category-eng"));
        Assert.Equal(HttpStatusCode.Redirect, engSet.StatusCode);
        await AssertChatAsync(WhatsAppAuditCategories.Business, version + 2);
        Assert.Equal(2, await HistoryAsync());
    }

    [Fact]
    public async Task CaseAndTriagePagesRenderWhatsAppTabContactFeedLinkUnlinkRefusalAndSafeMedia()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var (inspectionId, triageId, keptMessageId, revokedMessageId, jpegBytes) =
            await SeedCaseAndMessagesAsync(factory.Services);
        Guid chatId;
        string triageReference;
        await using (var scope = factory.Services.CreateAsyncScope())
        await using (var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync())
        {
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(chat => chat.ChatJid == BusinessChatJid)
                .Select(chat => chat.Id)
                .SingleAsync();
            triageReference = await context.Cases
                .Where(item => item.Id == triageId)
                .Select(item => item.Reference)
                .SingleAsync();

            // An Instruction date staff changed does not move where the contact's
            // messages start: they still show from the day it was received.
            var inspectionCase = await context.Cases.SingleAsync(item => item.Id == inspectionId);
            inspectionCase.CorrectedReceivedAtUtc = At.AddYears(1);
            await context.SaveChangesAsync();
        }

        // Standard Case page renders Files -> WhatsApp · 0 tab.
        using var casePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        casePage.EnsureSuccessStatusCode();
        var caseHtml = await casePage.Content.ReadAsStringAsync();
        Assert.Contains("id=\"case-files-whatsapp\"", caseHtml, StringComparison.Ordinal);
        Assert.Contains("data-case-whatsapp-host", caseHtml, StringComparison.Ordinal);

        // Triage Case page also renders Files -> WhatsApp · 0 tab.
        using var triagePage = await client.GetAsync($"/Cases/{triageId:D}");
        triagePage.EnsureSuccessStatusCode();
        var triageHtml = await triagePage.Content.ReadAsStringAsync();
        Assert.Contains("id=\"triage-files-whatsapp\"", triageHtml, StringComparison.Ordinal);
        Assert.Contains("data-case-whatsapp-host", triageHtml, StringComparison.Ordinal);

        // Contact feed resolves Principal contact via ContactsAsync, ANDs VRM + search text,
        // marks form data-no-inplace, renders kept file for viewer, and hides revoked body.
        using var contactTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=vrm&search=bumper");
        contactTab.EnsureSuccessStatusCode();
        var contactHtml = await contactTab.Content.ReadAsStringAsync();
        Assert.Contains("data-no-inplace", contactHtml, StringComparison.Ordinal);
        Assert.Contains("Principal", contactHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", contactHtml, StringComparison.Ordinal);
        Assert.Contains("data-evidence-item", contactHtml, StringComparison.Ordinal);
        Assert.Contains($"/WhatsApp/Media/{keptMessageId:D}", contactHtml, StringComparison.Ordinal);

        // Unfiltered contact feed shows the revoked message as "Message deleted".
        using var allContactTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        allContactTab.EnsureSuccessStatusCode();
        var allContactHtml = await allContactTab.Content.ReadAsStringAsync();
        Assert.Contains("Message deleted", allContactHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked caption", allContactHtml, StringComparison.Ordinal);

        // Link message to standard Case via POST and verify it appears in the Linked sub-tab.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var linkResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, linkResponse.StatusCode);
        Assert.Contains("#case-files-whatsapp", linkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var linkedTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        linkedTab.EnsureSuccessStatusCode();
        var linkedHtml = await linkedTab.Content.ReadAsStringAsync();
        Assert.Contains("Linked to Case (1)", linkedHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", linkedHtml, StringComparison.Ordinal);
        // Open in WhatsApp opens the chat of the newest message shown.
        Assert.Contains($"href=\"/WhatsApp?chatId={chatId:D}\"", linkedHtml, StringComparison.Ordinal);

        // Refused Link (unknown message id) redirects and surfaces Core's refusal notice on the Case page.
        var refuseToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var refuseResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", refuseToken),
                new KeyValuePair<string, string>("messageIds", Guid.NewGuid().ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-missing")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, refuseResponse.StatusCode);
        using var afterRefusal = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterRefusal.EnsureSuccessStatusCode();
        var afterRefusalHtml = await afterRefusal.Content.ReadAsStringAsync();
        Assert.Contains("One or more selected messages could not be found.", afterRefusalHtml, StringComparison.Ordinal);

        // Unlink message from standard Case via POST and verify count returns to 0.
        var unlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var unlinkResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=UnlinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", unlinkToken),
                new KeyValuePair<string, string>("messageId", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-unlink-wa-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, unlinkResponse.StatusCode);

        using var afterUnlinkTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        afterUnlinkTab.EnsureSuccessStatusCode();
        var afterUnlinkHtml = await afterUnlinkTab.Content.ReadAsStringAsync();
        Assert.Contains("Linked to Case (0)", afterUnlinkHtml, StringComparison.Ordinal);

        // With no confirmed chat, the feed says so and names no contact.
        await SetContactLinkStateAsync(factory.Services, chatId, WhatsAppLinkStates.Suggested);
        using var noChatsTab = await client.GetAsync(
            $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        noChatsTab.EnsureSuccessStatusCode();
        var noChatsHtml = WebUtility.HtmlDecode(await noChatsTab.Content.ReadAsStringAsync());
        Assert.Contains(OperatorLabels.WhatsApp.NoContactChats, noChatsHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-contact-form", noChatsHtml, StringComparison.Ordinal);
        await SetContactLinkStateAsync(factory.Services, chatId, WhatsAppLinkStates.Confirmed);

        // Triage Case WhatsAppTab GET answers on a Triage Case and resolves its Principal contact.
        using var triageTab = await client.GetAsync(
            $"/Cases/{triageId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        triageTab.EnsureSuccessStatusCode();
        var triageTabHtml = await triageTab.Content.ReadAsStringAsync();
        Assert.Contains("Principal", triageTabHtml, StringComparison.Ordinal);
        Assert.Contains("Front bumper damage on XY12 ZZZ", triageTabHtml, StringComparison.Ordinal);

        // Triage Case Link & Unlink POSTs resolve Case kind from Core, redirect to #triage-files-whatsapp and write TriageStatus.
        var triageToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageLinkResponse = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageToken),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageLinkResponse.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageLinkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var triageAfterLink = await client.GetAsync($"/Cases/{triageId:D}");
        triageAfterLink.EnsureSuccessStatusCode();
        var triageAfterLinkHtml = await triageAfterLink.Content.ReadAsStringAsync();
        Assert.Contains("Linked to this Case.", triageAfterLinkHtml, StringComparison.Ordinal);

        var triageUnlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageUnlinkResponse = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=UnlinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageUnlinkToken),
                new KeyValuePair<string, string>("messageId", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-unlink-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageUnlinkResponse.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageUnlinkResponse.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        // The WhatsApp page finds a Triage Case and links a message to it.
        using var triageOptions = await client.GetAsync($"/WhatsApp?handler=CaseOptions&q={triageReference}");
        triageOptions.EnsureSuccessStatusCode();
        Assert.Contains($"value=\"{triageReference}\"", await triageOptions.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var pageLinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var pageLinkResponse = await client.PostAsync(
            "/WhatsApp?handler=LinkMessages",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", pageLinkToken),
                new KeyValuePair<string, string>("ChatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", keptMessageId.ToString("D")),
                new KeyValuePair<string, string>("caseReference", triageReference),
                new KeyValuePair<string, string>("operationKey", "test-page-link-wa-triage-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, pageLinkResponse.StatusCode);
        using var triageLinkedTab = await client.GetAsync($"/Cases/{triageId:D}?handler=WhatsAppTab&mode=linked");
        triageLinkedTab.EnsureSuccessStatusCode();
        Assert.Contains("Linked to Case (1)", await triageLinkedTab.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Kept JPEG serves inline with NoStore (revoked files must not stay cached); revoked media returns 404.
        using var mediaOk = await client.GetAsync($"/WhatsApp/Media/{keptMessageId:D}");
        mediaOk.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", mediaOk.Content.Headers.ContentType?.MediaType);
        Assert.True(mediaOk.Headers.CacheControl?.NoStore);
        Assert.Equal(jpegBytes, await mediaOk.Content.ReadAsByteArrayAsync());

        using var mediaRevoked = await client.GetAsync($"/WhatsApp/Media/{revokedMessageId:D}");
        Assert.Equal(HttpStatusCode.NotFound, mediaRevoked.StatusCode);

        // The small picture the message carries is served the same way; a message without one, or revoked, has none.
        using var thumbnail = await client.GetAsync($"/WhatsApp/Media/{keptMessageId:D}?thumbnail=true");
        thumbnail.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", thumbnail.Content.Headers.ContentType?.MediaType);
        Assert.True(thumbnail.Headers.CacheControl?.NoStore);
        Assert.Equal(jpegBytes, await thumbnail.Content.ReadAsByteArrayAsync());
        using var noThumbnail = await client.GetAsync($"/WhatsApp/Media/{revokedMessageId:D}?thumbnail=true");
        Assert.Equal(HttpStatusCode.NotFound, noThumbnail.StatusCode);
    }

    [Fact]
    public async Task ContactLinkingRelinkFileCollectionAndStaffLinkDecisions()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid chatId;
        Guid orgId;
        Guid repairerId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var hash = new string('C', 64);
            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-msg-cached", BusinessChatJid, At) with
                        {
                            MessageType = "image",
                            FileName = "cached.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1024,
                            FileHash = hash,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            orgId = principal.OrganizationId;
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
            chatId = chat.Id;
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = orgId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Phone,
                EvidenceSummary = "phone=447700900401",
                CreatedAtUtc = At,
                OperationKey = "wa-admin-suggest-1",
                Version = 1
            });
            // A suggested Repairer beside the Principal: a decision for whoever opens the chat.
            repairerId = Guid.NewGuid();
            context.Add(new OrganizationEntity { Id = repairerId, Name = "Oakwood Repairs", Role = "repairer", Active = true, Version = 0 });
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = repairerId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Name,
                EvidenceSummary = "name=OAKWOOD",
                CreatedAtUtc = At,
                OperationKey = "wa-admin-suggest-repairer",
                Version = 1
            });
            await context.SaveChangesAsync();
        }

        // Admin sees Confirm, Dismiss, Add contact link and File collection; a cached file says it was not collected and cannot be asked for.
        using var initial = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        initial.EnsureSuccessStatusCode();
        var initialHtml = await initial.Content.ReadAsStringAsync();
        Assert.Contains($"data-wa-confirm-contact=\"{orgId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-dismiss-contact=\"{orgId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-file-collection-form", initialHtml, StringComparison.Ordinal);
        Assert.Contains("cached.jpg", initialHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.NotCollectedNoContact, WebUtility.HtmlDecode(initialHtml), StringComparison.Ordinal);
        Assert.DoesNotContain("Request file", initialHtml, StringComparison.Ordinal);

        // ContactOptions endpoint returns QDOS with its current version for Admin.
        using var optionsRes = await client.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        optionsRes.EnsureSuccessStatusCode();
        var optionsJson = await optionsRes.Content.ReadAsStringAsync();
        Assert.Contains(orgId.ToString("D"), optionsJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"version\":1", optionsJson, StringComparison.Ordinal);

        // Confirm suggested contact.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var confirmRes = await client.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("contactName", "QDOS"),
                new KeyValuePair<string, string>("contactRole", "principal"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-confirm-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, confirmRes.StatusCode);

        using var afterConfirm = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterConfirm.EnsureSuccessStatusCode();
        var afterConfirmHtml = await afterConfirm.Content.ReadAsStringAsync();
        Assert.Contains("Confirmed Principal: QDOS.", afterConfirmHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-unlink-contact=\"{orgId:D}\"", afterConfirmHtml, StringComparison.Ordinal);

        // Edit contact note (version is now 2).
        var noteToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var noteRes = await client.PostAsync(
            "/WhatsApp?handler=SetContactNote",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", noteToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "2"),
                new KeyValuePair<string, string>("note", "Main claims desk"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-note-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, noteRes.StatusCode);

        using var afterNote = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterNote.EnsureSuccessStatusCode();
        var afterNoteHtml = await afterNote.Content.ReadAsStringAsync();
        Assert.Contains("Note updated.", afterNoteHtml, StringComparison.Ordinal);
        Assert.Contains("data-link-note=\"Main claims desk\"", afterNoteHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("· Main claims desk", afterNoteHtml, StringComparison.Ordinal);
        Assert.Contains($"/Administration/Contacts/Edit/{orgId:D}", afterNoteHtml, StringComparison.Ordinal);

        // Set per-chat file collection override to false (chat version starts at 1 after ApplyBatchAsync).
        var collectToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var invalidCollect = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", "unexpected"),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("operationKey", "wa-invalid-collect")
            ]));
        Assert.Equal(HttpStatusCode.BadRequest, invalidCollect.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.Id == chatId);
            Assert.Null(chat.AutoIngestImagesOverride);
            Assert.Equal(1, chat.Version);
        }

        using var collectRes = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", "false"),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-collect-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, collectRes.StatusCode);

        using var afterCollect = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterCollect.EnsureSuccessStatusCode();
        var afterCollectHtml = await afterCollect.Content.ReadAsStringAsync();
        Assert.Contains("File collection updated.", afterCollectHtml, StringComparison.Ordinal);

        using var missingCollect = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "2"),
                new KeyValuePair<string, string>("operationKey", "wa-missing-collect")
            ]));
        Assert.Equal(HttpStatusCode.BadRequest, missingCollect.StatusCode);

        using var duplicateCollect = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", ""),
                new KeyValuePair<string, string>("collect", "false"),
                new KeyValuePair<string, string>("expectedVersion", "2"),
                new KeyValuePair<string, string>("operationKey", "wa-duplicate-collect")
            ]));
        Assert.Equal(HttpStatusCode.BadRequest, duplicateCollect.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.Id == chatId);
            Assert.False(chat.AutoIngestImagesOverride);
            Assert.Equal(2, chat.Version);
        }

        using var resetCollect = await client.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", collectToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", ""),
                new KeyValuePair<string, string>("expectedVersion", "2"),
                new KeyValuePair<string, string>("operationKey", "wa-reset-collect")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, resetCollect.StatusCode);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.Id == chatId);
            Assert.Null(chat.AutoIngestImagesOverride);
            Assert.Equal(3, chat.Version);
        }

        // Unlink confirmed contact (version is now 3 -> becomes 4 dismissed).
        var unlinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var unlinkRes = await client.PostAsync(
            "/WhatsApp?handler=UnlinkContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", unlinkToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "3"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-unlink-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, unlinkRes.StatusCode);

        using var afterUnlink = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterUnlink.EnsureSuccessStatusCode();
        var afterUnlinkHtml = await afterUnlink.Content.ReadAsStringAsync();
        Assert.Contains("Contact link removed.", afterUnlinkHtml, StringComparison.Ordinal);

        // Relink the previously unlinked contact using the version returned by ContactOptions (version 4).
        using var relinkOptionsRes = await client.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        relinkOptionsRes.EnsureSuccessStatusCode();
        var relinkOptionsJson = await relinkOptionsRes.Content.ReadAsStringAsync();
        Assert.Contains("\"version\":4", relinkOptionsJson, StringComparison.Ordinal);

        var relinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var relinkRes = await client.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", relinkToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "4"),
                new KeyValuePair<string, string>("operationKey", "wa-admin-relink-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, relinkRes.StatusCode);

        using var afterRelink = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        afterRelink.EnsureSuccessStatusCode();
        var afterRelinkHtml = await afterRelink.Content.ReadAsStringAsync();
        Assert.Contains("Contact link saved.", afterRelinkHtml, StringComparison.Ordinal);
        Assert.Contains($"data-confirmed-contact=\"{orgId:D}\"", afterRelinkHtml, StringComparison.Ordinal);

        // An Engineer decides links too: the Manage menu, Confirm, Dismiss, Add contact link, Edit note and
        // Unlink are drawn, ContactOptions answers, and the confirmed link unlinks and confirms again at the
        // version the options return. The contact's own page stays an Administrator's.
        using var engFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme));
        });
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-engineer", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        }
        using var engClient = await SignInAsync(engFactory, "wa-engineer", "Password-1");
        using var engPage = await engClient.GetAsync($"/WhatsApp?chatId={chatId:D}");
        engPage.EnsureSuccessStatusCode();
        var engHtml = await engPage.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-manage-menu", engHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-link-contact-open", engHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-note-open", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-confirm-contact=\"{repairerId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-dismiss-contact=\"{repairerId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-unlink-contact=\"{orgId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-contact-note-dialog\"", engHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"wa-link-contact-dialog\"", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-file-collection-form", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"/Administration/Contacts/Edit/{orgId:D}", engHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-back", engHtml, StringComparison.Ordinal);

        using var engOptions = await engClient.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        Assert.Equal(HttpStatusCode.OK, engOptions.StatusCode);
        var engOptionsJson = await engOptions.Content.ReadAsStringAsync();
        Assert.Contains(orgId.ToString("D"), engOptionsJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"version\":5", engOptionsJson, StringComparison.Ordinal);

        var engToken = ExtractAntiforgery(engHtml);
        using var engUnlink = await engClient.PostAsync(
            "/WhatsApp?handler=UnlinkContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "5"),
                new KeyValuePair<string, string>("operationKey", "wa-eng-unlink")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engUnlink.StatusCode);
        using var afterEngUnlink = await engClient.GetAsync(engUnlink.Headers.Location!);
        afterEngUnlink.EnsureSuccessStatusCode();
        var afterEngUnlinkHtml = WebUtility.HtmlDecode(await afterEngUnlink.Content.ReadAsStringAsync());
        Assert.Contains("Contact link removed.", afterEngUnlinkHtml, StringComparison.Ordinal);

        using var engRelinkOptions = await engClient.GetAsync($"/WhatsApp?handler=ContactOptions&chatId={chatId:D}&q=QDOS");
        engRelinkOptions.EnsureSuccessStatusCode();
        var engRelinkOptionsJson = await engRelinkOptions.Content.ReadAsStringAsync();
        Assert.Contains("\"version\":6", engRelinkOptionsJson, StringComparison.Ordinal);

        engToken = ExtractAntiforgery(afterEngUnlinkHtml);
        using var engConfirm = await engClient.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", orgId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "6"),
                new KeyValuePair<string, string>("operationKey", "wa-eng-relink")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engConfirm.StatusCode);
        using var afterEngConfirm = await engClient.GetAsync(engConfirm.Headers.Location!);
        afterEngConfirm.EnsureSuccessStatusCode();
        var afterEngConfirmHtml = WebUtility.HtmlDecode(await afterEngConfirm.Content.ReadAsStringAsync());
        Assert.Contains("Contact link saved.", afterEngConfirmHtml, StringComparison.Ordinal);
        Assert.Contains($"data-confirmed-contact=\"{orgId:D}\"", afterEngConfirmHtml, StringComparison.Ordinal);

        // File collection is still an Administrator's: not drawn, and its post is refused (never 500).
        engToken = ExtractAntiforgery(afterEngConfirmHtml);
        using var engCollect = await engClient.PostAsync(
            "/WhatsApp?handler=SetFileCollection",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", chatId.ToString("D")),
                new KeyValuePair<string, string>("collect", "false"),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("operationKey", "wa-eng-collect")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engCollect.StatusCode);
        Assert.Contains("/Account/AccessDenied", engCollect.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaseWhatsAppActionsKeepEditSessionAcrossFileAndChaseGateQueryByStateAndALinkedFileWaitsOnTriage()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var (inspectionId, triageId, keptInboundId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);

        // Seed an outbound kept JPEG (for File to Case + Record chase) and a cached uncollected file (linked to the Triage Case).
        Guid outboundId;
        Guid uncollectedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(2);
            var hashOut = new string('D', 64);
            var hashUnc = new string('E', 64);
            var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, now,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, now, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, now, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-msg-outbound", BusinessChatJid, now) with
                        {
                            FromMe = true,
                            MessageType = "image",
                            Caption = "Chasing images for XY12 ZZZ",
                            FileName = "chase.jpg",
                            MimeType = "image/jpeg",
                            FileSize = jpegBytes.Length,
                            FileHash = hashOut,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-msg-triage-uncached", BusinessChatJid, now.AddMinutes(1)) with
                        {
                            MessageType = "image",
                            FileName = "triage-photo.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1024,
                            FileHash = hashUnc,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, now, CancellationToken.None);
            var outKey = await staging.StoreAsync(hashOut, jpegBytes, "image/jpeg", CancellationToken.None);
            await store.RecordStagedMediaAsync("default", "wa-msg-outbound", outKey, hashOut, 1, now, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            outboundId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-msg-outbound")
                .Select(m => m.Id)
                .SingleAsync();
            uncollectedId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-msg-triage-uncached")
                .Select(m => m.Id)
                .SingleAsync();
        }

        // Link both outbound and inbound messages to inspection Case (currently NotReady).
        var linkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var linkRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", linkToken),
                new KeyValuePair<string, string>("messageIds", outboundId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", keptInboundId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-actions-link-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, linkRes.StatusCode);

        // Claim an edit lease on the NotReady Case.
        long caseVersion;
        string leaseToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new ClaimCaseEditLeaseRequest(inspectionId, workflow!.Version, actor, "wa-actions-lease-1"),
                CancellationToken.None);
            caseVersion = lease.Version;
            leaseToken = lease.Token;
        }

        // Fragment GET with edit lease on NotReady: File to Case & Chase shown on outbound; Query ABSENT (not Report sent).
        using var tabReq = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        tabReq.Headers.Add("X-Pegasus-Edit-Lease", leaseToken);
        using var tabRes = await client.SendAsync(tabReq);
        tabRes.EnsureSuccessStatusCode();
        var tabHtml = await tabRes.Content.ReadAsStringAsync();
        Assert.Contains($"data-case-wa-file=\"{outboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.Contains($"data-case-wa-chase-panel=\"{outboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-case-wa-chase-panel=\"{keptInboundId:D}\"", tabHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-query-panel=", tabHtml, StringComparison.Ordinal);

        // File kept JPEG to Case: ExecuteCaseCommandAsync reclaims the lease so the Case stays in edit mode.
        var fileToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var fileRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=FileWhatsAppMedia",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", fileToken),
                new KeyValuePair<string, string>("messageId", outboundId.ToString("D")),
                new KeyValuePair<string, string>("target", WhatsAppFileTarget.Image.ToString()),
                new KeyValuePair<string, string>("expectedVersion", caseVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken),
                new KeyValuePair<string, string>("operationKey", "wa-actions-file-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, fileRes.StatusCode);

        using var afterFilePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterFilePage.EnsureSuccessStatusCode();
        var afterFileHtml = await afterFilePage.Content.ReadAsStringAsync();
        Assert.Contains("Filed to Case Images.", afterFileHtml, StringComparison.Ordinal);
        var reclaimedLeaseMatch = Regex.Match(afterFileHtml, """name="editLeaseToken"\s+value="([^"]+)""");
        var reclaimedVersionMatch = Regex.Match(afterFileHtml, """name="expectedVersion"\s+value="(\d+)""");
        Assert.True(reclaimedLeaseMatch.Success, "Case must remain in edit mode with a reclaimed lease after filing.");
        Assert.True(reclaimedVersionMatch.Success);
        var reclaimedLease = reclaimedLeaseMatch.Groups[1].Value;
        var reclaimedVersion = reclaimedVersionMatch.Groups[1].Value;
        Assert.NotEqual(leaseToken, reclaimedLease);

        // Record WhatsApp chase using the reclaimed lease (Case stays in edit mode).
        var chaseToken = ExtractAntiforgery(afterFileHtml);
        using var chaseRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=RecordWhatsAppChase",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", chaseToken),
                new KeyValuePair<string, string>("messageId", outboundId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", reclaimedVersion),
                new KeyValuePair<string, string>("editLeaseToken", reclaimedLease),
                new KeyValuePair<string, string>("targetParty", "QDOS Desk"),
                new KeyValuePair<string, string>("outcome", "Answered"),
                new KeyValuePair<string, string>("note", "Confirmed photos sent"),
                new KeyValuePair<string, string>("operationKey", "wa-actions-chase-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, chaseRes.StatusCode);

        using var afterChasePage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterChasePage.EnsureSuccessStatusCode();
        var afterChaseHtml = await afterChasePage.Content.ReadAsStringAsync();
        Assert.Contains("Chase recorded.", afterChaseHtml, StringComparison.Ordinal);

        // Move Case to ReportSent: Open query is now offered on the inbound message and succeeds.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {CaseLifecycleState.ReportSent.ToString()} WHERE CaseId = {inspectionId}");
        }

        using var reportSentTab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        reportSentTab.EnsureSuccessStatusCode();
        var reportSentHtml = await reportSentTab.Content.ReadAsStringAsync();
        Assert.Contains($"data-case-wa-query-panel=\"{keptInboundId:D}\"", reportSentHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-case-wa-query-panel=\"{outboundId:D}\"", reportSentHtml, StringComparison.Ordinal);

        var queryToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var queryRes = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=OpenWhatsAppQuery",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", queryToken),
                new KeyValuePair<string, string>("messageId", keptInboundId.ToString("D")),
                new KeyValuePair<string, string>("queryCategory", "TpiQuery:RepairCosts"),
                new KeyValuePair<string, string>("details", "Asked for estimate breakdown"),
                new KeyValuePair<string, string>("operationKey", "wa-actions-query-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, queryRes.StatusCode);

        using var afterQueryPage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        afterQueryPage.EnsureSuccessStatusCode();
        var afterQueryHtml = await afterQueryPage.Content.ReadAsStringAsync();
        Assert.Contains("Query opened.", afterQueryHtml, StringComparison.Ordinal);

        // Reload Linked tab: shows Filed in Images and Chase recorded.
        using var afterActionsTab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        afterActionsTab.EnsureSuccessStatusCode();
        var afterActionsHtml = await afterActionsTab.Content.ReadAsStringAsync();
        Assert.Contains("Filed in Images", afterActionsHtml, StringComparison.Ordinal);
        Assert.Contains("Chase recorded", afterActionsHtml, StringComparison.Ordinal);

        // A cached file of a message linked to a Triage Case is asked for by the link.
        var triageLinkToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var triageLinkRes = await client.PostAsync(
            $"/Cases/{triageId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", triageLinkToken),
                new KeyValuePair<string, string>("messageIds", uncollectedId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-triage-link-uncollected")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, triageLinkRes.StatusCode);
        Assert.Contains("#triage-files-whatsapp", triageLinkRes.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        using var triageLinkedTab = await client.GetAsync($"/Cases/{triageId:D}?handler=WhatsAppTab&mode=linked");
        triageLinkedTab.EnsureSuccessStatusCode();
        var triageLinkedHtml = await triageLinkedTab.Content.ReadAsStringAsync();
        Assert.Contains("triage-photo.jpg", triageLinkedHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.WaitingForUpload, triageLinkedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Request file", triageLinkedHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyDeploymentOutboundLabelUnknownTypeAlbumAndRoleTakenConfirmOmitted()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        // Empty deployment shows "No chats yet."
        using var emptyRes = await client.GetAsync("/WhatsApp");
        emptyRes.EnsureSuccessStatusCode();
        var emptyHtml = await emptyRes.Content.ReadAsStringAsync();
        Assert.Contains(OperatorLabels.WhatsApp.NoChatsYet, emptyHtml, StringComparison.Ordinal);

        Guid chatId;
        Guid quoteParentId;
        Guid firstImageId;
        Guid secondImageId;
        Guid partLinkedAId;
        Guid partLinkedBId;
        Guid competingOrgId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
            var linkMessages = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>();
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var linkedCase = await createCase.ExecuteAsync(
                new(actor, "wa-redesign-case-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Pat Reed", ClaimNumber: "WA-RD-1", VehicleRegistration: "RD12ABC")),
                CancellationToken.None);

            var hash1 = new string('1', 64);
            var hash2 = new string('2', 64);
            var hash3 = new string('3', 64);
            var hash4 = new string('4', 64);
            var hash5 = new string('5', 64);
            var hashVoice = new string('6', 64);
            var ownNumbers = new WhatsAppOwnNumbers(ColleagueOwnPhones);
            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "Northgate Desk", true, null, "Northgate Desk", "Main claims group description", null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("false_447700900401@g.us_3EB0REALSTANZA_447700900999@s.whatsapp.net", BusinessChatJid, At) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            Body = "Parent question for quote test."
                        },
                        EmptyMessage("wa-redesign-me", BusinessChatJid, At.AddSeconds(5)) with
                        {
                            FromMe = true,
                            SenderDisplayName = "Me",
                            QuotedStanzaId = "3EB0REALSTANZA",
                            QuotedBody = "Parent question for quote test.",
                            Body = "Confirmed, thanks."
                        },
                        EmptyMessage("wa-redesign-colleague", BusinessChatJid, At.AddSeconds(8)) with
                        {
                            FromMe = false,
                            SenderDisplayName = "Alex Colleague",
                            SenderPhoneNormalized = "447700900555",
                            Body = "Colleague follow-up."
                        },
                        EmptyMessage("wa-redesign-poll", BusinessChatJid, At.AddSeconds(10)) with
                        {
                            MessageType = "poll_creation",
                            Body = null
                        },
                        EmptyMessage("wa-redesign-ptt", BusinessChatJid, At.AddSeconds(12)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "ptt",
                            FileName = "voice.ogg",
                            MimeType = "audio/ogg",
                            FileSize = 4096,
                            FileHash = hashVoice,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-1", BusinessChatJid, At.AddSeconds(20)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            Caption = "First photo caption",
                            FileName = "front.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash1,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-2", BusinessChatJid, At.AddSeconds(30)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "side.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash2,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-alb-3-captioned", BusinessChatJid, At.AddSeconds(40)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            Caption = "Second photo caption must not drop",
                            FileName = "rear.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash3,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-part-a", BusinessChatJid, At.AddMinutes(5)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "linked-a.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash4,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-redesign-part-b", BusinessChatJid, At.AddMinutes(5).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "unlinked-b.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = hash5,
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                ownNumbers, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            competingOrgId = Guid.NewGuid();
            context.Add(new OrganizationEntity
            {
                Id = competingOrgId,
                Role = "principal",
                Name = "Competing Principal Ltd",
                Version = 0
            });
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
            chatId = chat.Id;
            quoteParentId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "false_447700900401@g.us_3EB0REALSTANZA_447700900999@s.whatsapp.net")
                .Select(m => m.Id)
                .SingleAsync();
            firstImageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-alb-1")
                .Select(m => m.Id)
                .SingleAsync();
            secondImageId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-alb-2")
                .Select(m => m.Id)
                .SingleAsync();
            partLinkedAId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-part-a")
                .Select(m => m.Id)
                .SingleAsync();
            partLinkedBId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-redesign-part-b")
                .Select(m => m.Id)
                .SingleAsync();

            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = principal.OrganizationId,
                State = WhatsAppLinkStates.Confirmed,
                EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = At,
                OperationKey = "wa-redesign-confirmed-principal",
                Version = 1
            });
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chatId,
                OrganizationId = competingOrgId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Name,
                EvidenceSummary = "name=COMPETING",
                CreatedAtUtc = At,
                OperationKey = "wa-redesign-suggested-principal",
                Version = 1
            });
            await context.SaveChangesAsync();

            // Link only part A of the second image pair so it must not group with unlinked part B.
            await linkMessages.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, linkedCase.CaseId, [partLinkedAId], null, "wa-redesign-part-link-1"),
                CancellationToken.None);
        }

        using var pageRes = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        pageRes.EnsureSuccessStatusCode();
        var html = await pageRes.Content.ReadAsStringAsync();

        // Outbound FromMe reads Collision Engineers (never Me); colleague's own phone keeps colleague's name on outbound side.
        Assert.Contains("<div class=\"wa-run-sender\">Collision Engineers</div>", html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"wa-run-sender\">Alex Colleague</div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(">Me<", html, StringComparison.Ordinal);

        // Bare stanza quote links to real-shaped stored provider id and shows parent sender name.
        Assert.Contains($"<a class=\"wa-quote\" href=\"#wa-msg-{quoteParentId:D}\">", html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"wa-quote-sender\">Ray</span>", html, StringComparison.Ordinal);

        // Unknown/non-text message type renders exact muted element; voice note with file hash renders Audio not collected.
        Assert.Contains($"<div class=\"wa-msg-body wa-msg-body--muted\">{OperatorLabels.WhatsApp.Poll}</div>", html, StringComparison.Ordinal);
        Assert.Contains($"<div class=\"wa-msg-body wa-msg-body--muted\">{OperatorLabels.WhatsApp.AudioNotCollected}</div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("voice.ogg", html, StringComparison.Ordinal);

        // Group description is rendered.
        Assert.Contains("Main claims group description", html, StringComparison.Ordinal);

        // Consecutive uncaptioned images group as one album; a subsequent captioned photo breaks the album so its caption is kept.
        Assert.Contains("data-wa-album=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-wa-album-ids=\"{firstImageId:D},{secondImageId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("First photo caption", html, StringComparison.Ordinal);
        Assert.Contains("Second photo caption must not drop", html, StringComparison.Ordinal);

        // Part-linked pair must not group into one album.
        Assert.DoesNotContain($"data-wa-album-ids=\"{partLinkedAId:D},{partLinkedBId:D}\"", html, StringComparison.Ordinal);

        // Confirm is omitted for a second suggested Principal while one is already confirmed.
        Assert.DoesNotContain($"data-wa-confirm-contact=\"{competingOrgId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains($"data-wa-dismiss-contact=\"{competingOrgId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("Unlink existing Principal first.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RegistrationsReadFromAMessageOrAnAlbumAreChipsThatOpenTheMatchingCases()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid chatId;
        Guid textId;
        Guid albumFirstId;
        Guid albumSecondId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "Northgate Desk", true, null, "Northgate Desk", null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-vrm-text", BusinessChatJid, At) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            Body = "The car is VR12ABC.",
                            FreshRegistrations = ["VR12ABC"]
                        },
                        EmptyMessage("wa-vrm-alb-1", BusinessChatJid, At.AddMinutes(1)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            Caption = "Front of VR34DEF",
                            FileName = "front.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = new string('1', 64),
                            IsMediaLocallyCached = true,
                            FreshRegistrations = ["VR34DEF"]
                        },
                        EmptyMessage("wa-vrm-alb-2", BusinessChatJid, At.AddMinutes(1).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Ray",
                            SenderPhoneNormalized = "447700900999",
                            MessageType = "image",
                            FileName = "side.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 2048,
                            FileHash = new string('2', 64),
                            IsMediaLocallyCached = true
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = (await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid)).Id;
            textId = await MessageIdAsync(context, "wa-vrm-text");
            albumFirstId = await MessageIdAsync(context, "wa-vrm-alb-1");
            albumSecondId = await MessageIdAsync(context, "wa-vrm-alb-2");
        }

        using var pageRes = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        pageRes.EnsureSuccessStatusCode();
        var html = await pageRes.Content.ReadAsStringAsync();

        // A single message draws its registration as a chip that searches Cases by it.
        var textHtml = Regex.Match(html, $@"<article id=""wa-msg-{textId:D}"".*?</article>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(textHtml);
        Assert.Contains("<a class=\"wa-vrm-chip\" href=\"/Search?registration=VR12ABC\">VR12ABC</a>", textHtml, StringComparison.Ordinal);

        // An album draws the registration one of its parts carries the same way, once.
        var albumHtml = Regex.Match(html, $@"<article id=""wa-msg-{albumFirstId:D}"".*?</article>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(albumHtml);
        Assert.Contains($"data-wa-album-ids=\"{albumFirstId:D},{albumSecondId:D}\"", albumHtml, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(albumHtml, "class=\"wa-vrm-chip\""));
        Assert.Contains("<a class=\"wa-vrm-chip\" href=\"/Search?registration=VR34DEF\">VR34DEF</a>", albumHtml, StringComparison.Ordinal);

        static Task<Guid> MessageIdAsync(PegasusDbContext context, string providerMessageId) =>
            context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == providerMessageId)
                .Select(m => m.Id)
                .SingleAsync();
    }

    [Fact]
    public async Task ReaderFieldsDrawThumbnailLocationPollEventAndHideWhenRevoked()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        var thumbB64 = Convert.ToBase64String(SampleThumbnailJpeg);
        Guid chatId;
        Guid singleThumbId;
        Guid videoThumbId;
        Guid albumKeptId;
        Guid albumThumbId;
        Guid sharedAlbum1Id;
        Guid sharedAlbum2Id;
        Guid sharedAlbum3Id;
        Guid diffAlbum1Id;
        Guid diffAlbum2Id;
        Guid revokedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
            var hashKept = new string('7', 64);
            var hashThumb = new string('8', 64);
            var hashVideo = new string('9', 64);
            var hashRevoked = new string('A', 64);

            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [new WhatsAppChatInput(BusinessChatJid, "Field Desk", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                    null,
                    [
                        EmptyMessage("wa-rf-thumb-only", BusinessChatJid, At) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "yard-photo.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 1048576,
                            FileHash = hashThumb,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-video-thumb", BusinessChatJid, At.AddMinutes(3)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "video",
                            FileName = "walkaround.mp4",
                            MimeType = "video/mp4",
                            FileSize = 4194304,
                            FileHash = hashVideo,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-alb-kept", BusinessChatJid, At.AddMinutes(6)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "alb-kept.jpg",
                            MimeType = "image/jpeg",
                            FileSize = SampleThumbnailJpeg.Length,
                            FileHash = hashKept,
                            IsMediaLocallyCached = true
                        },
                        EmptyMessage("wa-rf-alb-thumb", BusinessChatJid, At.AddMinutes(6).AddSeconds(15)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "alb-thumb.jpg",
                            MimeType = "image/jpeg",
                            FileSize = 524288,
                            FileHash = hashThumb,
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-1", BusinessChatJid, At.AddMinutes(8)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-2", BusinessChatJid, At.AddMinutes(8).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-shared-3", BusinessChatJid, At.AddMinutes(8).AddSeconds(20)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-location", BusinessChatJid, At.AddMinutes(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "location",
                            LocationText = "Unit 4, Example Road",
                            Latitude = 51.50125,
                            Longitude = -0.12345
                        },
                        EmptyMessage("wa-rf-poll", BusinessChatJid, At.AddMinutes(11)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "poll_creation",
                            PollName = "Which day for inspection?"
                        },
                        EmptyMessage("wa-rf-event", BusinessChatJid, At.AddMinutes(12)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "event_creation",
                            EventName = "Site visit at storage yard"
                        },
                        EmptyMessage("wa-rf-revoked", BusinessChatJid, At.AddMinutes(13)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            FileName = "secret-revoked.jpg",
                            MimeType = "image/jpeg",
                            FileHash = hashRevoked,
                            InlineThumbnailBase64 = thumbB64,
                            LocationText = "Secret revoked address",
                            Latitude = 52.11111,
                            Longitude = -1.22222,
                            PollName = "Secret revoked poll",
                            EventName = "Secret revoked event",
                            RevokedAtUtc = At.AddMinutes(14)
                        },
                        EmptyMessage("wa-rf-diff-1", BusinessChatJid, At.AddMinutes(15)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = true,
                            InlineThumbnailBase64 = thumbB64
                        },
                        EmptyMessage("wa-rf-diff-2", BusinessChatJid, At.AddMinutes(15).AddSeconds(10)) with
                        {
                            SenderDisplayName = "Sam",
                            MessageType = "image",
                            MimeType = "image/jpeg",
                            IsMediaLocallyCached = false,
                            InlineThumbnailBase64 = thumbB64
                        }
                    ],
                    null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var keptKey = await staging.StoreAsync(hashKept, SampleThumbnailJpeg, "image/jpeg", CancellationToken.None);
            await store.RecordStagedMediaAsync("default", "wa-rf-alb-kept", keptKey, hashKept, 1, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(c => c.ChatJid == BusinessChatJid)
                .Select(c => c.Id)
                .SingleAsync();
            singleThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-thumb-only")
                .Select(m => m.Id)
                .SingleAsync();
            videoThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-video-thumb")
                .Select(m => m.Id)
                .SingleAsync();
            albumKeptId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-alb-kept")
                .Select(m => m.Id)
                .SingleAsync();
            albumThumbId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-alb-thumb")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum1Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-1")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum2Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-2")
                .Select(m => m.Id)
                .SingleAsync();
            sharedAlbum3Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-shared-3")
                .Select(m => m.Id)
                .SingleAsync();
            diffAlbum1Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-diff-1")
                .Select(m => m.Id)
                .SingleAsync();
            diffAlbum2Id = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-diff-2")
                .Select(m => m.Id)
                .SingleAsync();
            revokedId = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(m => m.ProviderMessageId == "wa-rf-revoked")
                .Select(m => m.Id)
                .SingleAsync();
        }

        using var pageRes = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        pageRes.EnsureSuccessStatusCode();
        var html = await pageRes.Content.ReadAsStringAsync();

        // Single image and video with thumbnail and no held file draw non-expanding preview via Media?thumbnail=true (never data:).
        Assert.Contains($"/WhatsApp/Media/{singleThumbId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"/WhatsApp/Media/{videoThumbId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(OperatorLabels.WhatsApp.NotOnOfficePc, html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.NotCollectedVideo, html, StringComparison.Ordinal);
        Assert.DoesNotContain("data:image/", html, StringComparison.OrdinalIgnoreCase);

        // Mixed album (held + unheld) keeps both in one grid, omits a shared state on the foot line,
        // and places the per-tile state on the unheld tile only.
        var mixedAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{albumKeptId:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(mixedAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{albumKeptId:D},{albumThumbId:D}\"", mixedAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"/WhatsApp/Media/{albumThumbId:D}?thumbnail=true", mixedAlbumHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(2)}</span>", mixedAlbumHtml, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(mixedAlbumHtml, "wa-album-tile-state"));
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotOnOfficePc}</span>", mixedAlbumHtml, StringComparison.Ordinal);

        // Album whose parts share one not-held state shows that state once on the foot line and puts no state label on tiles.
        var sharedAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{sharedAlbum1Id:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(sharedAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{sharedAlbum1Id:D},{sharedAlbum2Id:D},{sharedAlbum3Id:D}\"", sharedAlbumHtml, StringComparison.Ordinal);
        Assert.Contains(
            $"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(3)} · {OperatorLabels.WhatsApp.NotCollectedNoContact}</span>",
            sharedAlbumHtml,
            StringComparison.Ordinal);
        Assert.DoesNotContain("wa-album-tile-state", sharedAlbumHtml, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(sharedAlbumHtml, Regex.Escape(OperatorLabels.WhatsApp.NotCollectedNoContact)));

        // Album whose unheld parts differ keeps per-tile state labels beneath each preview and omits a shared foot state.
        var diffAlbumHtml = Regex.Match(
            html,
            $@"<article id=""wa-msg-{diffAlbum1Id:D}"".*?</article>",
            RegexOptions.Singleline).Value;
        Assert.NotEmpty(diffAlbumHtml);
        Assert.Contains($"data-wa-album-ids=\"{diffAlbum1Id:D},{diffAlbum2Id:D}\"", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-album-meta>{OperatorLabels.WhatsApp.AlbumPhotosCount(2)}</span>", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotCollectedNoContact}</span>", diffAlbumHtml, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"wa-album-tile-state\">{OperatorLabels.WhatsApp.NotOnOfficePc}</span>", diffAlbumHtml, StringComparison.Ordinal);

        // Shared location draws text and coordinates with no outbound link.
        Assert.Contains("data-wa-location", html, StringComparison.Ordinal);
        Assert.Contains("Unit 4, Example Road", html, StringComparison.Ordinal);
        Assert.Contains("51.50125, -0.12345", html, StringComparison.Ordinal);

        // Poll and event draw their names.
        Assert.Contains("data-wa-poll", html, StringComparison.Ordinal);
        Assert.Contains("Which day for inspection?", html, StringComparison.Ordinal);
        Assert.Contains("data-wa-event", html, StringComparison.Ordinal);
        Assert.Contains("Site visit at storage yard", html, StringComparison.Ordinal);

        // Revoked message shows none of thumbnail, location, coordinates, poll name or event name.
        Assert.Contains(OperatorLabels.WhatsApp.MessageDeleted, html, StringComparison.Ordinal);
        Assert.DoesNotContain($"/WhatsApp/Media/{revokedId:D}?thumbnail=true", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret revoked address", html, StringComparison.Ordinal);
        Assert.DoesNotContain("52.11111", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked poll", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret revoked event", html, StringComparison.Ordinal);

        // Media thumbnail handler serves the JPEG with NoStore and 404s when revoked.
        using var thumbRes = await client.GetAsync($"/WhatsApp/Media/{singleThumbId:D}?thumbnail=true");
        thumbRes.EnsureSuccessStatusCode();
        Assert.Equal("image/jpeg", thumbRes.Content.Headers.ContentType?.MediaType);
        Assert.True(thumbRes.Headers.CacheControl?.NoStore);
        Assert.Equal(SampleThumbnailJpeg, await thumbRes.Content.ReadAsByteArrayAsync());

        using var revokedThumbRes = await client.GetAsync($"/WhatsApp/Media/{revokedId:D}?thumbnail=true");
        Assert.Equal(HttpStatusCode.NotFound, revokedThumbRes.StatusCode);
    }

    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// How FileWhatsAppMediaToCase names the document add it makes under a filing's key; the
    /// occurrence stores that name while the filing's history keeps the bare key.
    /// </summary>
    private const string DocumentKeySuffix = "-document";

    /// <summary>A second ready file on the business chat: a kept image on a message no Case holds, under the SHA-256 of its bytes.</summary>
    private static async Task<Guid> SeedReadyImageAsync(
        IServiceProvider services, string providerId, string mimeType, byte[]? content = null)
    {
        content ??= PngBytes;
        await using var scope = services.CreateAsyncScope();
        var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(3);
        var hash = Convert.ToHexString(SHA256.HashData(content));
        var key = await staging.StoreAsync(hash, new ReadOnlyMemory<byte>(content), mimeType, CancellationToken.None);
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
            context.Add(new RetainedWhatsAppMessageEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chat.Id,
                ProviderMessageId = providerId,
                FromMe = false,
                SenderDisplayName = "Chloe Norris",
                TimestampUtc = now,
                MessageType = "image",
                FileName = "extra.png",
                MimeType = mimeType,
                FileSize = content.Length,
                FileHash = hash,
                IsMediaLocallyCachedOnHost = true,
                TriageDisposition = "Undecided",
                RetainedAtUtc = now,
                UpdatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        await store.RecordStagedMediaAsync("default", providerId, key, hash, content.Length, now, CancellationToken.None);
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            return await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.ProviderMessageId == providerId)
                .Select(item => item.Id)
                .SingleAsync();
        }
    }

    [Fact]
    public async Task LinkingAndFilingTwoReadyFilesReclaimsAStaffLeaseBetweenThemAndARetryAddsNothing()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondId = await SeedReadyImageAsync(factory.Services, "wa-link-file-png", "image/png");

        await using var scope = factory.Services.CreateAsyncScope();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var workflows = scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var useCase = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesAndFileReadyMedia>();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var before = (await workflows.GetAsync(inspectionId, CancellationToken.None))!.Version;
        var lease = await leases.ClaimAsync(new(inspectionId, before, actor, "wa-link-file-lease-1"), CancellationToken.None);

        // One request links both messages and files both; a member of staff's first write ends the lease, so the
        // second needs the version read again and the lease claimed again, or the guard would refuse it.
        var result = await useCase.ExecuteAsync(
            new(actor, inspectionId, [keptId, secondId], "ready files", "wa-link-file-1", lease.Version, lease.Token),
            CancellationToken.None);

        Assert.Equal(2, result.Linked);
        Assert.Equal(0, result.AlreadyLinked);
        Assert.Equal(WhatsAppFilingStop.None, result.Stop);
        Assert.Equal([WhatsAppReadyFileState.Filed, WhatsAppReadyFileState.Filed], result.Files.Select(file => file.State).ToArray());
        Assert.All(result.Files, file => Assert.Equal(WhatsAppFileTarget.Image, file.Target));

        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var occurrences = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId)
                .ToListAsync();
            Assert.Equal(2, occurrences.Count);
            Assert.Equal(
                new[] { keptId, secondId }
                    .Select(id => LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(inspectionId, id) + DocumentKeySuffix)
                    .Order(StringComparer.Ordinal).ToArray(),
                occurrences.Select(item => item.OperationKey).Order(StringComparer.Ordinal).ToArray());
            var links = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId && item.UnlinkedAtUtc == null)
                .ToListAsync();
            Assert.Equal(
                occurrences.Select(item => item.Id).Order().ToArray(),
                links.Select(item => item.PromotedCaseDocumentId!.Value).Order().ToArray());
            var workflow = await context.Set<CaseWorkflowEntity>().AsNoTracking().SingleAsync(item => item.CaseId == inspectionId);
            // Two adds, one version each; the lease the second write ended was the one claimed again before it.
            Assert.Equal(before + 2, workflow.Version);
            Assert.Null(workflow.EditLeaseHolder);
        }

        // The same key again, with a fresh lease: both files already on the Case, nothing added, the version still.
        var after = (await workflows.GetAsync(inspectionId, CancellationToken.None))!.Version;
        var fresh = await leases.ClaimAsync(new(inspectionId, after, actor, "wa-link-file-lease-2"), CancellationToken.None);
        var retry = await useCase.ExecuteAsync(
            new(actor, inspectionId, [keptId, secondId], "ready files", "wa-link-file-1", fresh.Version, fresh.Token),
            CancellationToken.None);

        Assert.Equal(0, retry.Linked);
        Assert.Equal(2, retry.AlreadyLinked);
        Assert.Equal(WhatsAppFilingStop.None, retry.Stop);
        Assert.Equal([WhatsAppReadyFileState.AlreadyFiled, WhatsAppReadyFileState.AlreadyFiled], retry.Files.Select(file => file.State).ToArray());
        Assert.Equal(
            result.Files.Select(file => file.CaseDocumentId!.Value).ToArray(),
            retry.Files.Select(file => file.CaseDocumentId!.Value).ToArray());
        Assert.Equal(after, (await workflows.GetAsync(inspectionId, CancellationToken.None))!.Version);
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            Assert.Equal(2, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == inspectionId));
        }
    }

    [Fact]
    public async Task TheSameMessageFilesToEachOfTwoLinkedCasesUnderItsOwnKeyWithoutColliding()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        var (firstId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);

        await using var scope = factory.Services.CreateAsyncScope();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var workflows = scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var links = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>();
        var useCase = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesAndFileReadyMedia>();
        var secondId = (await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(actor, "wa-two-cases-b", "QDOS", CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "WA-6", VehicleRegistration: "XY12ZZZ")),
            CancellationToken.None)).CaseId;
        await links.ExecuteAsync(new(actor, firstId, [keptId], "both Cases", "wa-two-cases-link-a"), CancellationToken.None);
        await links.ExecuteAsync(new(actor, secondId, [keptId], "both Cases", "wa-two-cases-link-b"), CancellationToken.None);

        // Filed to each Case in turn, each under that Case's lease.
        foreach (var caseId in new[] { firstId, secondId })
        {
            var version = (await workflows.GetAsync(caseId, CancellationToken.None))!.Version;
            var lease = await leases.ClaimAsync(new(caseId, version, actor, $"wa-two-cases-lease-{caseId:N}"), CancellationToken.None);
            var result = await useCase.ExecuteAsync(
                new(actor, caseId, [keptId], "both Cases", $"wa-two-cases-file-{caseId:N}", lease.Version, lease.Token),
                CancellationToken.None);
            // The message already stood on the Case; the action linked nothing new and filed its file.
            Assert.Equal(0, result.Linked);
            Assert.Equal(1, result.AlreadyLinked);
            var filed = Assert.Single(result.Files);
            Assert.Equal(WhatsAppReadyFileState.Filed, filed.State);
        }

        // The message's key is the Case's and the message's: one occurrence on each Case under its own key, the
        // document keys distinct, and a filing history row and an image-completion history row for each. (A key made
        // from the message alone collided on CaseHistory's operation key, unique across every Case.)
        var firstKey = LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(firstId, keptId);
        var secondKey = LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(secondId, keptId);
        Assert.NotEqual(firstKey, secondKey);
        await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var occurrences = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .Where(item => item.SourceOccurrenceIdentity == $"whatsapp:{keptId:N}")
            .ToListAsync();
        Assert.Equal(2, occurrences.Count);
        Assert.Equal(
            new[] { (firstId, firstKey), (secondId, secondKey) }.Select(item => (item.Item1, item.Item2 + DocumentKeySuffix)).Order().ToArray(),
            occurrences.Select(item => (item.CaseId, item.OperationKey)).Order().ToArray());
        var messageLinks = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            .Where(item => item.MessageId == keptId && item.UnlinkedAtUtc == null)
            .ToListAsync();
        Assert.Equal(
            occurrences.Select(item => (item.CaseId, item.Id)).Order().ToArray(),
            messageLinks.Select(item => (item.CaseId, item.PromotedCaseDocumentId!.Value)).Order().ToArray());
        var history = await context.Set<ActionHistoryEntity>().AsNoTracking()
            .Where(item => item.EventKind == "whatsapp_media_filed" && (item.CorrelationId == firstKey || item.CorrelationId == secondKey))
            .ToListAsync();
        Assert.Equal(2, history.Count);
        Assert.Equal(2, history.Select(item => item.CorrelationId).Distinct().Count());
        var completions = await context.Set<CaseHistoryEntity>().AsNoTracking()
            .Where(item => item.EventType == "case_images_completed_from_added_image" && (item.CaseId == firstId || item.CaseId == secondId))
            .ToListAsync();
        Assert.Equal(2, completions.Count);
        Assert.Equal(2, completions.Select(item => item.CaseId).Distinct().Count());
        Assert.Equal(2, completions.Select(item => item.OperationKey).Distinct().Count());
    }

    /// <summary>(Case id, lease token, the version the lease was claimed at), as the File to Case test claims it.</summary>
    private static async Task<(string Token, long Version)> ClaimLeaseAsync(IServiceProvider services, Guid caseId, string operationKey)
    {
        await using var scope = services.CreateAsyncScope();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>().GetAsync(caseId, CancellationToken.None);
        var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
            new(caseId, workflow!.Version, actor, operationKey),
            CancellationToken.None);
        return (lease.Token, lease.Version);
    }

    /// <summary>A held PDF document on the business chat that no Case has linked yet.</summary>
    private static async Task<Guid> SeedReadyPdfAsync(IServiceProvider services, string providerId)
    {
        await using var scope = services.CreateAsyncScope();
        var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(4);
        var pdfBytes = IntakeTestEvidence.CreatePdf("Estimate");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pdfBytes));
        var key = await staging.StoreAsync(hash, new ReadOnlyMemory<byte>(pdfBytes), "application/pdf", CancellationToken.None);
        var id = Guid.NewGuid();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using (var context = await dbFactory.CreateDbContextAsync())
        {
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
            context.Add(new RetainedWhatsAppMessageEntity
            {
                Id = id,
                ChatId = chat.Id,
                ProviderMessageId = providerId,
                FromMe = false,
                SenderDisplayName = "Chloe Norris",
                TimestampUtc = now,
                MessageType = "document",
                FileName = "estimate.pdf",
                MimeType = "application/pdf",
                FileSize = pdfBytes.Length,
                FileHash = hash,
                IsMediaLocallyCachedOnHost = true,
                TriageDisposition = "Undecided",
                RetainedAtUtc = now,
                UpdatedAtUtc = now
            });
            await context.SaveChangesAsync();
        }

        await store.RecordStagedMediaAsync("default", providerId, key, hash, pdfBytes.Length, now, CancellationToken.None);
        return id;
    }

    /// <summary>A media message on the business chat whose file is not yet held in Pegasus.</summary>
    private static async Task<Guid> SeedUnheldMediaAsync(
        IServiceProvider services,
        string providerId,
        bool cachedOnOfficePc = false,
        char hashChar = 'C')
    {
        await using var scope = services.CreateAsyncScope();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(5);
        var id = Guid.NewGuid();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
        context.Add(new RetainedWhatsAppMessageEntity
        {
            Id = id,
            ChatId = chat.Id,
            ProviderMessageId = providerId,
            FromMe = false,
            SenderDisplayName = "Chloe Norris",
            TimestampUtc = now,
            MessageType = "image",
            FileName = "waiting.jpg",
            MimeType = "image/jpeg",
            FileSize = 1024,
            FileHash = new string(hashChar, 64),
            IsMediaLocallyCachedOnHost = cachedOnOfficePc,
            TriageDisposition = "Undecided",
            RetainedAtUtc = now,
            UpdatedAtUtc = now
        });
        await context.SaveChangesAsync();
        return id;
    }

    /// <summary>A plain text message on the business chat carrying no file.</summary>
    private static async Task<Guid> SeedTextMessageAsync(IServiceProvider services, string providerId)
    {
        await using var scope = services.CreateAsyncScope();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(6);
        var id = Guid.NewGuid();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
        context.Add(new RetainedWhatsAppMessageEntity
        {
            Id = id,
            ChatId = chat.Id,
            ProviderMessageId = providerId,
            FromMe = false,
            SenderDisplayName = "Chloe Norris",
            TimestampUtc = now,
            MessageType = "chat",
            Body = "Just checking in",
            TriageDisposition = "Undecided",
            RetainedAtUtc = now,
            UpdatedAtUtc = now
        });
        await context.SaveChangesAsync();
        return id;
    }

    /// <summary>A message marked staged in SQL whose blob is absent from staging, so filing refuses with NoFileToFile.</summary>
    private static async Task<Guid> SeedMissingStagedBlobAsync(IServiceProvider services, string providerId)
    {
        await using var scope = services.CreateAsyncScope();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(7);
        var id = Guid.NewGuid();
        var sha = new string('E', 64);
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
        context.Add(new RetainedWhatsAppMessageEntity
        {
            Id = id,
            ChatId = chat.Id,
            ProviderMessageId = providerId,
            FromMe = false,
            SenderDisplayName = "Chloe Norris",
            TimestampUtc = now,
            MessageType = "image",
            FileName = "missing-blob.jpg",
            MimeType = "image/jpeg",
            FileSize = 1024,
            FileHash = sha,
            IsMediaLocallyCachedOnHost = true,
            StagedBlobKey = WhatsAppMediaKeys.KeyOf(sha),
            StagedBlobSha256 = sha,
            TriageDisposition = "Undecided",
            RetainedAtUtc = now,
            UpdatedAtUtc = now
        });
        await context.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task TheContactFeedOffersTheFilingChoiceOnlyWhileTheCaseIsEdited()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, triageId, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var textOnlyId = await SeedTextMessageAsync(factory.Services, "wa-choice-ready-attr-text");

        // Reading (letter C): the choice stays visible and disabled with its reason beside Link to Case, and holds no edit-session inputs.
        using var reading = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        reading.EnsureSuccessStatusCode();
        var readingHtml = await reading.Content.ReadAsStringAsync();
        var readingBar = Regex.Match(readingHtml, """<form[^>]*data-wa-bulk-bar.*?</form>""", RegexOptions.Singleline).Value;
        Assert.NotEmpty(readingBar);
        Assert.Contains("File ready media to Case", readingBar, StringComparison.Ordinal);
        Assert.Matches(@"<input type=""checkbox"" name=""fileReadyMedia"" value=""true"" disabled\s*/>", readingBar);
        Assert.Contains(OperatorLabels.WhatsApp.StartEditingToFileMedia, readingBar, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-ready-count", readingBar, StringComparison.Ordinal);
        Assert.True(readingBar.IndexOf("Link to Case", StringComparison.Ordinal) < readingBar.IndexOf("fileReadyMedia", StringComparison.Ordinal));
        Assert.DoesNotContain("name=\"expectedVersion\"", readingBar, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"editLeaseToken\"", readingBar, StringComparison.Ordinal);

        // Editing: the unticked choice and ready-count line beside Link to Case, with the page's version, lease, and per-tick readiness markers.
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-lease-1");
        using var editingRequest = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        editingRequest.Headers.Add("X-Pegasus-Edit-Lease", leaseToken);
        using var editing = await client.SendAsync(editingRequest);
        editing.EnsureSuccessStatusCode();
        var editingHtml = await editing.Content.ReadAsStringAsync();
        var bar = Regex.Match(editingHtml, """<form[^>]*data-wa-bulk-bar.*?</form>""", RegexOptions.Singleline).Value;
        Assert.NotEmpty(bar);
        Assert.Contains("File ready media to Case", bar, StringComparison.Ordinal);
        Assert.Matches(@"<input type=""checkbox"" name=""fileReadyMedia"" value=""true""\s*/>", bar);
        Assert.DoesNotContain("checked", bar, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.StartEditingToFileMedia, bar, StringComparison.Ordinal);
        Assert.Contains("data-wa-ready-count", bar, StringComparison.Ordinal);
        Assert.Contains($"data-wa-ready-none=\"{OperatorLabels.WhatsApp.NoSelectedMessageReadyToFile}\"", bar, StringComparison.Ordinal);
        Assert.Contains($"data-wa-ready-one=\"{OperatorLabels.WhatsApp.ReadyFilesSelectionSingleTemplate}\"", bar, StringComparison.Ordinal);
        Assert.Contains($"data-wa-ready-many=\"{OperatorLabels.WhatsApp.ReadyFilesSelectionPluralTemplate}\"", bar, StringComparison.Ordinal);
        Assert.Contains($">{OperatorLabels.WhatsApp.NoSelectedMessageReadyToFile}</span>", bar, StringComparison.Ordinal);
        Assert.True(bar.IndexOf("Link to Case", StringComparison.Ordinal) < bar.IndexOf("fileReadyMedia", StringComparison.Ordinal));
        Assert.Contains($"name=\"expectedVersion\" value=\"{version}\"", bar, StringComparison.Ordinal);
        Assert.Contains($"name=\"editLeaseToken\" value=\"{leaseToken}\"", bar, StringComparison.Ordinal);
        Assert.Contains($"data-wa-msg-tick=\"{keptId:D}\" data-wa-msg-ready=\"true\"", editingHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-msg-tick=\"{textOnlyId:D}\" data-wa-msg-ready=\"false\"", editingHtml, StringComparison.Ordinal);

        // A Triage Case takes none (letter K), as it takes no File to Case.
        using var triage = await client.GetAsync($"/Cases/{triageId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        triage.EnsureSuccessStatusCode();
        var triageHtml = await triage.Content.ReadAsStringAsync();
        Assert.DoesNotContain("name=\"fileReadyMedia\"", triageHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.StartEditingToFileMedia, triageHtml, StringComparison.Ordinal);

        // Not offered on the main WhatsApp page's bulk bar (letter F).
        Guid businessChatId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            businessChatId = await context.Set<WhatsAppChatEntity>()
                .Where(item => item.ChatJid == BusinessChatJid)
                .Select(item => item.Id)
                .SingleAsync();
        }

        using var whatsAppPage = await client.GetAsync($"/WhatsApp?chatId={businessChatId:D}");
        whatsAppPage.EnsureSuccessStatusCode();
        var whatsAppHtml = await whatsAppPage.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-bulk-bar", whatsAppHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"fileReadyMedia\"", whatsAppHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosedAndHeldCasesShowTheDisabledFilingChoiceAndAllowLinkOnly()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (heldId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondId = await SeedReadyImageAsync(factory.Services, "wa-choice-ck-png", "image/png");

        Guid closedId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            closedId = (await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(actor, "wa-web-closed-1", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-CLOSED", VehicleRegistration: "XY12ZZZ")),
                CancellationToken.None)).CaseId;
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            await context.CaseWorkflows
                .Where(item => item.CaseId == heldId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, nameof(CaseLifecycleState.Held)));
            await context.CaseWorkflows
                .Where(item => item.CaseId == closedId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.State, nameof(CaseLifecycleState.PrincipalCancelled)));
        }

        static void AssertDisabledFilingChoice(string tabHtml)
        {
            var bar = Regex.Match(tabHtml, """<form[^>]*data-wa-bulk-bar.*?</form>""", RegexOptions.Singleline).Value;
            Assert.NotEmpty(bar);
            Assert.Contains("Link to Case", bar, StringComparison.Ordinal);
            Assert.Contains("File ready media to Case", bar, StringComparison.Ordinal);
            Assert.Matches(@"<input type=""checkbox"" name=""fileReadyMedia"" value=""true"" disabled\s*/>", bar);
            Assert.Contains(OperatorLabels.WhatsApp.StartEditingToFileMedia, bar, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"expectedVersion\"", bar, StringComparison.Ordinal);
            Assert.DoesNotContain("name=\"editLeaseToken\"", bar, StringComparison.Ordinal);
        }

        // Held without a lease: disabled choice with reason.
        using (var heldRead = await client.GetAsync($"/Cases/{heldId:D}?handler=WhatsAppTab&mode=contact&filter=all"))
        {
            heldRead.EnsureSuccessStatusCode();
            AssertDisabledFilingChoice(await heldRead.Content.ReadAsStringAsync());
        }

        // Held WITH an active edit lease: still disabled with reason (letter K).
        var (heldLeaseToken, heldVersion) = await ClaimLeaseAsync(factory.Services, heldId, "wa-choice-held-lease-1");
        using (var heldEditingRequest = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{heldId:D}?handler=WhatsAppTab&mode=contact&filter=all"))
        {
            heldEditingRequest.Headers.Add("X-Pegasus-Edit-Lease", heldLeaseToken);
            using var heldEditing = await client.SendAsync(heldEditingRequest);
            heldEditing.EnsureSuccessStatusCode();
            AssertDisabledFilingChoice(await heldEditing.Content.ReadAsStringAsync());
        }

        // Held: ordinary link-only POST succeeds without filing, and posting fileReadyMedia=true with a valid lease still links only.
        var token1 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var heldLinkOnly = await client.PostAsync(
            $"/Cases/{heldId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token1),
                new KeyValuePair<string, string>("messageIds", secondId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-held-link-only")
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, heldLinkOnly.StatusCode);
        }

        var token2 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var heldWithFileChoice = await client.PostAsync(
            $"/Cases/{heldId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token2),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-held-link-file"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", heldVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", heldLeaseToken)
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, heldWithFileChoice.StatusCode);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var heldLinks = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .Where(item => item.CaseId == heldId && item.UnlinkedAtUtc == null)
                .ToListAsync();
            Assert.Equal(2, heldLinks.Count);
            Assert.All(heldLinks, link => Assert.Null(link.PromotedCaseDocumentId));
            Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == heldId));
        }

        using (var heldPage = await client.GetAsync($"/Cases/{heldId:D}?section=files"))
        {
            heldPage.EnsureSuccessStatusCode();
            var html = await heldPage.Content.ReadAsStringAsync();
            Assert.Contains("Linked to ", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Filed to Case", html, StringComparison.Ordinal);
            Assert.Contains(OperatorLabels.WhatsApp.EditLeaseRequiredNotice, html, StringComparison.Ordinal);
        }

        // Closed: disabled choice with reason, link-only POST works, and fileReadyMedia=true still links without filing.
        using (var closedTab = await client.GetAsync($"/Cases/{closedId:D}?handler=WhatsAppTab&mode=contact&filter=all"))
        {
            closedTab.EnsureSuccessStatusCode();
            AssertDisabledFilingChoice(await closedTab.Content.ReadAsStringAsync());
        }

        var token3 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var closedLinkOnly = await client.PostAsync(
            $"/Cases/{closedId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token3),
                new KeyValuePair<string, string>("messageIds", secondId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-closed-link-only")
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, closedLinkOnly.StatusCode);
        }

        var token4 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var closedWithFileChoice = await client.PostAsync(
            $"/Cases/{closedId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token4),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-closed-link-file"),
                new KeyValuePair<string, string>("fileReadyMedia", "true")
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, closedWithFileChoice.StatusCode);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var closedLinks = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .Where(item => item.CaseId == closedId && item.UnlinkedAtUtc == null)
                .ToListAsync();
            Assert.Equal(2, closedLinks.Count);
            Assert.All(closedLinks, link => Assert.Null(link.PromotedCaseDocumentId));
            Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == closedId));
        }

        using (var closedPage = await client.GetAsync($"/Cases/{closedId:D}?section=files"))
        {
            closedPage.EnsureSuccessStatusCode();
            var html = await closedPage.Content.ReadAsStringAsync();
            Assert.Contains("Linked to ", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Filed to Case", html, StringComparison.Ordinal);
            Assert.Contains(OperatorLabels.WhatsApp.EditLeaseRequiredNotice, html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LinkingWithTheChoiceFilesTheHeldFilesOnceAndKeepsTheEditSession()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var untickedId = await SeedReadyImageAsync(factory.Services, "wa-choice-unticked", "image/png");
        var pdfId = await SeedReadyPdfAsync(factory.Services, "wa-choice-pdf");
        var waitingId = await SeedUnheldMediaAsync(factory.Services, "wa-choice-waiting");
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-lease-2");

        // Unticked (default): links without filing and leaves the edit lease intact.
        var untickedToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var untickedResponse = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", untickedToken),
                new KeyValuePair<string, string>("messageIds", untickedId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-link-unticked"),
                new KeyValuePair<string, string>("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken)
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, untickedResponse.StatusCode);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.Equal(1, await context.Set<WhatsAppMessageCaseLinkEntity>().CountAsync(item => item.CaseId == inspectionId && item.MessageId == untickedId && item.UnlinkedAtUtc == null));
            Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == inspectionId));
        }

        // Ticked: links the selection, files each held image/document once, leaves unheld waiting media linked only, and reclaims the lease.
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", pdfId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", waitingId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-link-1"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken)
            ]));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("#case-files-whatsapp", response.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var occurrences = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId)
                .ToListAsync();
            Assert.Equal(2, occurrences.Count);
            var imageOccurrence = Assert.Single(occurrences, item => item.OperationKey == LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(inspectionId, keptId) + DocumentKeySuffix);
            var pdfOccurrence = Assert.Single(occurrences, item => item.OperationKey == LinkWhatsAppMessagesAndFileReadyMedia.FileOperationKey(inspectionId, pdfId) + DocumentKeySuffix);
            Assert.Equal(DocumentSemanticRole.Image, imageOccurrence.SemanticRole);
            Assert.Equal(DocumentSemanticRole.Other, pdfOccurrence.SemanticRole);

            var links = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId && item.UnlinkedAtUtc == null)
                .ToDictionaryAsync(item => item.MessageId);
            Assert.Equal(4, links.Count);
            Assert.Equal(imageOccurrence.Id, links[keptId].PromotedCaseDocumentId);
            Assert.Equal(pdfOccurrence.Id, links[pdfId].PromotedCaseDocumentId);
            Assert.Null(links[untickedId].PromotedCaseDocumentId);
            Assert.Null(links[waitingId].PromotedCaseDocumentId);
        }

        // The approved v63 warning notice names the waiting file and its state, and the edit session is kept via lease reclaim.
        using var page = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("data-case-warning", html, StringComparison.Ordinal);
        Assert.Contains(
            "Linked 3 messages to this Case. 1 file filed to Images, 1 file filed to Documents. 1 file was not filed: waiting.jpg (Not on office PC).",
            html,
            StringComparison.Ordinal);
        var reclaimed = Regex.Match(html, """name="editLeaseToken"\s+value="([^"]+)""");
        Assert.True(reclaimed.Success, "The Case stays in edit mode with a lease claimed again after the filing.");
        Assert.NotEqual(leaseToken, reclaimed.Groups[1].Value);
    }

    [Fact]
    public async Task LinkingWithTheChoiceReportsAllReadyAndNothingReadyOutcomes()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondImageId = await SeedReadyImageAsync(factory.Services, "wa-choice-all-ready-png", "image/png");
        var textOneId = await SeedTextMessageAsync(factory.Services, "wa-choice-nothing-ready-1");
        var textTwoId = await SeedTextMessageAsync(factory.Services, "wa-choice-nothing-ready-2");
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-outcomes-lease");

        // All ready: success confirmation without the not-filed sentence, lease reclaimed.
        var token1 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var allReady = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token1),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", secondImageId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-all-ready"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken)
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, allReady.StatusCode);
        }

        string reclaimedToken;
        long reclaimedVersion;
        using (var page1 = await client.GetAsync($"/Cases/{inspectionId:D}?section=files"))
        {
            page1.EnsureSuccessStatusCode();
            var html1 = await page1.Content.ReadAsStringAsync();
            Assert.Contains("data-confirmation", html1, StringComparison.Ordinal);
            Assert.DoesNotContain("data-case-warning", html1, StringComparison.Ordinal);
            Assert.Contains("Linked 2 messages to this Case. 2 files filed to Images.", html1, StringComparison.Ordinal);
            Assert.DoesNotContain("not filed", html1, StringComparison.Ordinal);
            var tokenMatch = Regex.Match(html1, """name="editLeaseToken"\s+value="([^"]+)""");
            Assert.True(tokenMatch.Success);
            reclaimedToken = tokenMatch.Groups[1].Value;
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var workflow = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>().GetAsync(inspectionId, CancellationToken.None);
            reclaimedVersion = workflow!.Version;
        }

        // Nothing ready (two text-only messages): success confirmation with the exact v63 nothing-ready sentence.
        var token2 = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var nothingReady = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token2),
                new KeyValuePair<string, string>("messageIds", textOneId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", textTwoId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-nothing-ready"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", reclaimedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", reclaimedToken)
            ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, nothingReady.StatusCode);
        }

        using var page2 = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        page2.EnsureSuccessStatusCode();
        var html2 = await page2.Content.ReadAsStringAsync();
        Assert.Contains("data-confirmation", html2, StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-warning", html2, StringComparison.Ordinal);
        Assert.Contains("Linked 2 messages to this Case. No selected message had a file ready to file.", html2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkingWithTheChoiceFromAPageWithoutAnEditSessionLinksAndSaysSo()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);

        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-link-2"),
                new KeyValuePair<string, string>("fileReadyMedia", "true")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            Assert.Equal(1, await context.Set<WhatsAppMessageCaseLinkEntity>().CountAsync(item => item.CaseId == inspectionId && item.UnlinkedAtUtc == null));
            Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == inspectionId));
        }

        using var page = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Linked to ", html, StringComparison.Ordinal);
        Assert.Contains("Start editing the Case to perform this action.", html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.NoFileToFile), html, StringComparison.Ordinal);
        Assert.DoesNotContain("Filed to Case", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LinkingWithTheChoiceStopsAndClearsEditModeWhenTheEditSessionEnded()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-lease-ended");

        // Load the Case page so the browser adopts the edit lease into TempData, then end the lease on the server.
        using (var editingPage = await client.GetAsync($"/Cases/{inspectionId:D}?section=files"))
        {
            editingPage.EnsureSuccessStatusCode();
            var editingHtml = await editingPage.Content.ReadAsStringAsync();
            Assert.Contains($"name=\"editLeaseToken\" value=\"{leaseToken}\"", editingHtml, StringComparison.Ordinal);
        }

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ReleaseAsync(
                new ReleaseCaseEditLeaseRequest(inspectionId, actor, "wa-choice-lease-release", leaseToken),
                CancellationToken.None);
        }

        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-link-ended"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken)
            ]));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("#case-files-whatsapp", response.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var link = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .SingleAsync(item => item.CaseId == inspectionId && item.MessageId == keptId && item.UnlinkedAtUtc == null);
            Assert.Null(link.PromotedCaseDocumentId);
            Assert.Equal(0, await context.Set<DocumentOccurrenceEntity>().CountAsync(item => item.CaseId == inspectionId));
        }

        using var page = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("Linked 1 message to this Case.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("No selected message had a file ready to file.", html, StringComparison.Ordinal);
        Assert.DoesNotContain("filed to Images", html, StringComparison.Ordinal);
        Assert.DoesNotContain("filed to Documents", html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.NoFileToFile), html, StringComparison.Ordinal);
        Assert.Contains("Start editing the Case to perform this action.", html, StringComparison.Ordinal);
        Assert.DoesNotMatch("""name="editLeaseToken"\s+value="([^"]+)""", html);
    }

    [Fact]
    public async Task LinkingWithTheChoiceReportsAFilingRefusalDistinctFromAMissingLease()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var missingBlobId = await SeedMissingStagedBlobAsync(factory.Services, "wa-choice-missing-blob");
        var thirdId = await SeedReadyImageAsync(factory.Services, "wa-choice-after-refusal", "image/png");
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-lease-refusal");

        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", antiforgery),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", missingBlobId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", thirdId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "wa-choice-link-refusal"),
                new KeyValuePair<string, string>("fileReadyMedia", "true"),
                new KeyValuePair<string, string>("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("editLeaseToken", leaseToken)
            ]));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("#case-files-whatsapp", response.Headers.Location?.ToString() ?? string.Empty, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var occurrences = await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId)
                .ToListAsync();
            Assert.Equal(2, occurrences.Count);
            var links = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
                .Where(item => item.CaseId == inspectionId && item.UnlinkedAtUtc == null)
                .ToDictionaryAsync(item => item.MessageId);
            Assert.Equal(3, links.Count);
            Assert.NotNull(links[keptId].PromotedCaseDocumentId);
            Assert.Null(links[missingBlobId].PromotedCaseDocumentId);
            Assert.NotNull(links[thirdId].PromotedCaseDocumentId);
        }

        using var page = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("data-case-warning", html, StringComparison.Ordinal);
        Assert.Contains(
            "Linked 3 messages to this Case. 2 files filed to Images. 1 file was not filed: missing-blob.jpg (This message has no kept file to file to the Case).",
            html,
            StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.EditLeaseRequiredNotice, html, StringComparison.Ordinal);
        var reclaimed = Regex.Match(html, """name="editLeaseToken"\s+value="([^"]+)""");
        Assert.True(reclaimed.Success, "A filing refusal keeps the edit session rather than ending it like a lost lease.");
        Assert.NotEqual(leaseToken, reclaimed.Groups[1].Value);
    }

    [Fact]
    public async Task LinkingWithTheChoiceRendersLargeOutcomeInPlaceWithoutCookieBloat()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, _, _, _) = await SeedCaseAndMessagesAsync(factory.Services);

        var messageIds = new List<Guid>(100);
        var fileNames = new List<string>(100);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(10);
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
            for (var index = 0; index < 100; index++)
            {
                var id = Guid.NewGuid();
                var fileName = $"{index:D3}-{new string('a', 270)}.jpg";
                messageIds.Add(id);
                fileNames.Add(fileName);
                context.Add(new RetainedWhatsAppMessageEntity
                {
                    Id = id,
                    ChatId = chat.Id,
                    ProviderMessageId = $"wa-large-{index:D3}",
                    FromMe = false,
                    SenderDisplayName = "Chloe Norris",
                    TimestampUtc = now.AddSeconds(index),
                    MessageType = "image",
                    FileName = fileName,
                    MimeType = "image/jpeg",
                    FileSize = 1024,
                    FileHash = $"{index:X64}",
                    IsMediaLocallyCachedOnHost = false,
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = now,
                    UpdatedAtUtc = now
                });
            }

            await context.SaveChangesAsync();
        }

        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-choice-large-lease");
        var antiforgery = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        var fields = new List<KeyValuePair<string, string>>(105)
        {
            new("__RequestVerificationToken", antiforgery),
            new("operationKey", "wa-choice-large-100"),
            new("fileReadyMedia", "true"),
            new("expectedVersion", version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("editLeaseToken", leaseToken)
        };
        foreach (var messageId in messageIds)
        {
            fields.Add(new("messageIds", messageId.ToString("D")));
        }

        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookieBytes = response.Headers.TryGetValues("Set-Cookie", out var setCookies)
            ? setCookies.Sum(value => System.Text.Encoding.UTF8.GetByteCount(value))
            : 0;
        Assert.True(setCookieBytes < 4096, $"Large outcome must render in-request without bloating cookies; got {setCookieBytes} bytes.");

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("data-case-warning", html, StringComparison.Ordinal);
        Assert.Contains("Linked 100 messages to this Case. 100 files were not filed: ", html, StringComparison.Ordinal);
        foreach (var fileName in fileNames)
        {
            Assert.Contains($"{fileName} (Not on office PC)", html, StringComparison.Ordinal);
        }

        // Subsequent navigation stays healthy because no giant warning was written into cookies.
        using var followUp = await client.GetAsync($"/Cases/{inspectionId:D}?section=files");
        followUp.EnsureSuccessStatusCode();
        var followUpHtml = await followUp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("data-case-warning", followUpHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void V63OutcomeNoticeAndReadySelectionLineMatchApprovedStringsAcrossAllBranches()
    {
        Assert.Equal("No selected message has a file ready to file.", OperatorLabels.WhatsApp.ReadyFilesSelectionLine(0, 0));
        Assert.Equal("No selected message has a file ready to file.", OperatorLabels.WhatsApp.ReadyFilesSelectionLine(0, 2));
        Assert.Equal("Files ready to file on 1 of 1 selected message.", OperatorLabels.WhatsApp.ReadyFilesSelectionLine(1, 1));
        Assert.Equal("Files ready to file on 1 of 2 selected messages.", OperatorLabels.WhatsApp.ReadyFilesSelectionLine(1, 2));
        Assert.Equal("Files ready to file on 2 of 3 selected messages.", OperatorLabels.WhatsApp.ReadyFilesSelectionLine(2, 3));

        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var id4 = Guid.NewGuid();

        var (mixedText, mixedWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 3,
            AlreadyLinked: 0,
            Files:
            [
                new(id1, WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Image, Guid.NewGuid(), null, "front.jpg"),
                new(id2, WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Document, Guid.NewGuid(), null, "estimate.pdf"),
                new(id3, WhatsAppReadyFileState.NotOnOfficePc, null, null, null, "MA59BDY_osf.jpg")
            ],
            Stop: WhatsAppFilingStop.None));
        Assert.True(mixedWarn);
        Assert.Equal("Linked 3 messages to this Case. 1 file filed to Images, 1 file filed to Documents. 1 file was not filed: MA59BDY_osf.jpg (Not on office PC).", mixedText);

        var (multiUnfiledText, multiUnfiledWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 4,
            AlreadyLinked: 0,
            Files:
            [
                new(id1, WhatsAppReadyFileState.WaitingForUpload, null, null, null, null),
                new(id2, WhatsAppReadyFileState.NotCollectedVideo, null, null, null, "clip.mp4"),
                new(id3, WhatsAppReadyFileState.NotCollectedAudio, null, null, null, "voice.ogg"),
                new(id4, WhatsAppReadyFileState.Refused, WhatsAppFileTarget.Image, null, WhatsAppCaseLinkError.NoFileToFile, "gone.jpg")
            ],
            Stop: WhatsAppFilingStop.None));
        Assert.True(multiUnfiledWarn);
        Assert.Equal(
            "Linked 4 messages to this Case. 4 files were not filed: File (Waiting for upload), clip.mp4 (Not collected (video)), voice.ogg (Audio not collected), gone.jpg (This message has no kept file to file to the Case).",
            multiUnfiledText);

        var (singleDocText, singleDocWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 1,
            AlreadyLinked: 0,
            Files: [new(id1, WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Document, Guid.NewGuid(), null, "a.pdf")],
            Stop: WhatsAppFilingStop.None));
        Assert.False(singleDocWarn);
        Assert.Equal("Linked 1 message to this Case. 1 file filed to Documents.", singleDocText);

        var (nothingReadyText, nothingReadyWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 2,
            AlreadyLinked: 0,
            Files:
            [
                new(id1, WhatsAppReadyFileState.NoReadyFile, null, null, null, null),
                new(id2, WhatsAppReadyFileState.NoReadyFile, null, null, null, null)
            ],
            Stop: WhatsAppFilingStop.None));
        Assert.False(nothingReadyWarn);
        Assert.Equal("Linked 2 messages to this Case. No selected message had a file ready to file.", nothingReadyText);

        // An all-AlreadyFiled retry has files and nothing newly filed: returns linked-count only (never "No selected message had a file ready to file.").
        var (retryWithTargetText, retryWithTargetWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 0,
            AlreadyLinked: 2,
            Files:
            [
                new(id1, WhatsAppReadyFileState.AlreadyFiled, WhatsAppFileTarget.Image, Guid.NewGuid(), null, "front.jpg"),
                new(id2, WhatsAppReadyFileState.AlreadyFiled, WhatsAppFileTarget.Document, Guid.NewGuid(), null, "estimate.pdf")
            ],
            Stop: WhatsAppFilingStop.None));
        Assert.False(retryWithTargetWarn);
        Assert.Equal("Linked 0 messages to this Case.", retryWithTargetText);

        var (retryWithoutTargetText, retryWithoutTargetWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 0,
            AlreadyLinked: 2,
            Files:
            [
                new(id1, WhatsAppReadyFileState.AlreadyFiled, null, Guid.NewGuid(), null, "front.jpg"),
                new(id2, WhatsAppReadyFileState.AlreadyFiled, null, Guid.NewGuid(), null, "estimate.pdf")
            ],
            Stop: WhatsAppFilingStop.None));
        Assert.False(retryWithoutTargetWarn);
        Assert.Equal("Linked 0 messages to this Case.", retryWithoutTargetText);

        var (endedText, endedWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 1,
            AlreadyLinked: 0,
            Files: [new(id1, WhatsAppReadyFileState.NotTried, WhatsAppFileTarget.Image, null, null, "front.jpg")],
            Stop: WhatsAppFilingStop.EditSessionEnded));
        Assert.False(endedWarn);
        Assert.Equal("Linked 1 message to this Case.", endedText);

        var (partFiledText, partFiledWarn) = OperatorLabels.WhatsApp.LinkAndFileOutcomeNotice(new(
            Linked: 2,
            AlreadyLinked: 0,
            Files:
            [
                new(id1, WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Image, Guid.NewGuid(), null, "front.jpg"),
                new(id2, WhatsAppReadyFileState.NotTried, WhatsAppFileTarget.Document, null, null, "estimate.pdf")
            ],
            Stop: WhatsAppFilingStop.EditSessionEnded));
        Assert.False(partFiledWarn);
        Assert.Equal("Linked 2 messages to this Case. 1 file filed to Images.", partFiledText);
    }

    [Fact]
    public async Task WaitingResultPreservesExistingMediaStatesWithoutCountingTextOrRevoked()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        var (inspectionId, _, keptId, revokedId, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var waitingUploadId = await SeedUnheldMediaAsync(factory.Services, "wa-wait-upload", cachedOnOfficePc: true, hashChar: 'D');
        var notOnOfficePcId = await SeedUnheldMediaAsync(factory.Services, "wa-wait-uncached", cachedOnOfficePc: false, hashChar: 'F');
        var textOnlyId = await SeedTextMessageAsync(factory.Services, "wa-wait-text");

        await using var scope = factory.Services.CreateAsyncScope();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, inspectionId, "wa-wait-lease-1");
        var useCase = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesAndFileReadyMedia>();

        var result = await useCase.ExecuteAsync(
            new(actor, inspectionId, [keptId, waitingUploadId, notOnOfficePcId, textOnlyId, revokedId], null, "wa-wait-file-1", version, leaseToken),
            CancellationToken.None);

        Assert.Equal(WhatsAppFilingStop.None, result.Stop);
        var byMessage = result.Files.ToDictionary(item => item.MessageId);
        Assert.Equal(WhatsAppReadyFileState.Filed, byMessage[keptId].State);
        Assert.Equal(WhatsAppReadyFileState.WaitingForUpload, byMessage[waitingUploadId].State);
        Assert.Equal(WhatsAppReadyFileState.NotOnOfficePc, byMessage[notOnOfficePcId].State);
        Assert.Equal(WhatsAppReadyFileState.NoReadyFile, byMessage[textOnlyId].State);
        Assert.Equal(WhatsAppReadyFileState.NoReadyFile, byMessage[revokedId].State);
        Assert.Equal(2, result.Files.Count(item => item.IsWaitingForMedia));
    }

    private static WebApplicationFactory<Program> ConfiguredPagesFactory(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));

    /// <summary>Three configured readers, as the office will have; their ids are the keys of <c>WhatsApp:Readers</c>.</summary>
    private static WebApplicationFactory<Program> ThreeReadersPagesFactory(IntakeWebApplicationFactory factory) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token");
            builder.UseSetting("WhatsApp:Readers:office2:Token", "test-whatsapp-pages-token-2");
            builder.UseSetting("WhatsApp:Readers:office3:Token", "test-whatsapp-pages-token-3");
        });

    /// <summary>
    /// Two messages of the business chat: one Collision Engineers sent (read,
    /// edited, one reaction, a receipt from Ray) and one received with the same
    /// reaction twice. Both stand linked to the Case.
    /// </summary>
    private static async Task<(Guid SentId, Guid SaidId)> SeedMarksAsync(IServiceProvider services, Guid? linkedCaseId)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(item => item.ChatJid == BusinessChatJid);
        var sent = new RetainedWhatsAppMessageEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chat.Id,
            ProviderMessageId = "wa-case-marks-sent",
            FromMe = true,
            TimestampUtc = At.AddMinutes(10),
            MessageType = "chat",
            Body = "Chasing the estimate",
            AckStatus = 3,
            LatestEditTimestampUtc = At.AddMinutes(11),
            ReactionsJson = """[{"senderJid":"447700900401@s.whatsapp.net","emoji":"+1","timestampUtc":"2031-05-06T10:31:00Z"}]""",
            TriageDisposition = "Undecided",
            RetainedAtUtc = At,
            UpdatedAtUtc = At
        };
        var said = new RetainedWhatsAppMessageEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chat.Id,
            ProviderMessageId = "wa-case-marks-said",
            FromMe = false,
            SenderDisplayName = "Ray",
            TimestampUtc = At.AddMinutes(12),
            MessageType = "chat",
            Body = "The estimate is on its way",
            ReactionsJson = """[{"senderJid":"a@s.whatsapp.net","emoji":"+1","timestampUtc":"2031-05-06T10:31:00Z"},{"senderJid":"b@s.whatsapp.net","emoji":"+1","timestampUtc":"2031-05-06T10:31:00Z"}]""",
            TriageDisposition = "Undecided",
            RetainedAtUtc = At,
            UpdatedAtUtc = At
        };
        context.Add(sent);
        context.Add(said);
        context.Add(new WhatsAppMessageReceiptEntity
        {
            MessageId = sent.Id, ReceiverJid = "447700900401@s.whatsapp.net", ReceiverDisplayName = "Ray",
            DeliveredAtUtc = At.AddMinutes(10).AddSeconds(5), ReadAtUtc = At.AddMinutes(10).AddSeconds(30)
        });
        await context.SaveChangesAsync();

        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        if (linkedCaseId is { } caseId)
        {
            await scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
                new WhatsAppManualCaseLink(actor, caseId, [sent.Id, said.Id], null, "wa-case-marks-link"),
                CancellationToken.None);
        }

        return (sent.Id, said.Id);
    }

    [Fact]
    public async Task TheCaseListsShowDeliveryEditsReactionsReceiptsAndTheChatsContactRole()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, _, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var (sentId, saidId) = await SeedMarksAsync(factory.Services, inspectionId);

        foreach (var mode in new[] { "linked", "contact" })
        {
            using var tab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode={mode}&filter=all");
            tab.EnsureSuccessStatusCode();
            var html = await tab.Content.ReadAsStringAsync();
            var sent = Regex.Match(
                html, $@"<article[^>]*data-case-wa-(?:msg|contact-msg)=""{sentId:D}"".*?</article>", RegexOptions.Singleline).Value;
            var said = Regex.Match(
                html, $@"<article[^>]*data-case-wa-(?:msg|contact-msg)=""{saidId:D}"".*?</article>", RegexOptions.Singleline).Value;
            Assert.NotEmpty(sent);
            Assert.NotEmpty(said);

            // What Collision Engineers sent carries its delivery state, its edit and its receipts, as on /WhatsApp.
            Assert.Contains("<span class=\"wa-ack--read\">Read</span>", sent, StringComparison.Ordinal);
            Assert.Contains("· Edited", sent, StringComparison.Ordinal);
            Assert.Contains("data-wa-receipts-open", sent, StringComparison.Ordinal);
            Assert.Contains("data-wa-receipts=\"[{&quot;name&quot;:&quot;Ray&quot;", sent, StringComparison.Ordinal);
            // What was received carries none of those, and its reactions are drawn as one pill, counted when repeated.
            Assert.DoesNotContain("data-wa-receipts-open", said, StringComparison.Ordinal);
            Assert.DoesNotContain("wa-ack--", said, StringComparison.Ordinal);
            Assert.DoesNotContain("· Edited", said, StringComparison.Ordinal);
            Assert.Matches(@"wa-reaction-pill"">[^<]* 2</span>", said);
            Assert.Single(Regex.Matches(said, "class=\"wa-reaction-pill\">"));
            Assert.Matches(@"wa-reaction-pill"">[^<]*</span>", sent);
            Assert.Single(Regex.Matches(sent, "class=\"wa-reaction-pill\">"));

            // A label beside the sender names the message's chat, its confirmed contact and that contact's role.
            // The dash is markup and stays as written; the dot comes from a label expression, which the
            // page encodes as &#xB7; like every other expression's dot.
            Assert.Matches(@"wa-tag-pill wa-tag-pill--neutral"">QDOS Desk — [^<]*&#xB7; Principal</span>", html);
            Assert.Single(Regex.Matches(html, "id=\"wa-receipts-dialog\""));
            Assert.Contains("data-wa-receipts-body", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheContactFeedTicksAndLinksSeveralMessagesAtOnce()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, keptId, revokedId, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var (firstId, secondId) = await SeedMarksAsync(factory.Services, linkedCaseId: null);

        using var feed = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        feed.EnsureSuccessStatusCode();
        var html = await feed.Content.ReadAsStringAsync();

        // Select, the bulk bar and a tick beside every message that can be linked; none beside a deleted one.
        Assert.Single(Regex.Matches(html, "data-wa-select-toggle"));
        Assert.Contains($"class=\"wa-bulk-bar\"", html, StringComparison.Ordinal);
        Assert.Contains("data-wa-bulk-bar", html, StringComparison.Ordinal);
        Assert.Contains("data-wa-selected-inputs", html, StringComparison.Ordinal);
        Assert.Contains("handler=LinkWhatsApp", html, StringComparison.Ordinal);
        foreach (var id in new[] { keptId, firstId, secondId })
        {
            Assert.Contains($"data-wa-msg-tick=\"{id:D}\"", html, StringComparison.Ordinal);
        }
        Assert.DoesNotContain($"data-wa-msg-tick=\"{revokedId:D}\"", html, StringComparison.Ordinal);
        Assert.Contains("wa-msg--no-tick", html, StringComparison.Ordinal);

        // Ticking two and pressing the bar's Link to Case posts both ids at once.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var response = await client.PostAsync(
            $"/Cases/{inspectionId:D}?handler=LinkWhatsApp",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("messageIds", keptId.ToString("D")),
                new KeyValuePair<string, string>("messageIds", firstId.ToString("D")),
                new KeyValuePair<string, string>("operationKey", "test-link-wa-ticks-1")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        using var linked = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
        linked.EnsureSuccessStatusCode();
        var linkedHtml = await linked.Content.ReadAsStringAsync();
        Assert.Contains("Linked to Case (2)", linkedHtml, StringComparison.Ordinal);
        // A message now on the Case has no tick: it cannot be linked twice.
        using var after = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=contact&filter=all");
        var afterHtml = await after.Content.ReadAsStringAsync();
        Assert.DoesNotContain($"data-wa-msg-tick=\"{keptId:D}\"", afterHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-msg-tick=\"{secondId:D}\"", afterHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCaseTabShowsAReaderStateOnlyWhenNoConfiguredReaderIsCurrent()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ThreeReadersPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, _, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        IDbContextFactory<PegasusDbContext> dbFactory;
        DateTimeOffset now;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        }

        // One reader's row, written directly: the store never moves a heartbeat back,
        // and a reader that goes silent is what these states need.
        async Task Report(string reader, bool running, int faults, DateTimeOffset heartbeat)
        {
            await using var context = await dbFactory.CreateDbContextAsync();
            var entity = await context.Set<WhatsAppBridgeStateEntity>().SingleOrDefaultAsync(item => item.Id == reader);
            entity ??= new WhatsAppBridgeStateEntity { Id = reader };
            entity.HostMachineName = reader.ToUpperInvariant();
            entity.LastHeartbeatUtc = heartbeat;
            entity.WhatsAppProcessRunning = running;
            entity.LoadedKeyCount = 1;
            entity.DecryptionFailureCount = faults;
            entity.LastFailureCode = faults > 0 ? WhatsAppBridgeHealthPolicy.DecryptFailureCode : null;
            if (entity.LastSuccessfulBatchUtc is null)
            {
                entity.LastSuccessfulBatchUtc = heartbeat;
            }

            if (context.Entry(entity).State == EntityState.Detached)
            {
                context.Add(entity);
            }

            await context.SaveChangesAsync();
        }

        async Task<string> TabAsync()
        {
            using var tab = await client.GetAsync($"/Cases/{inspectionId:D}?handler=WhatsAppTab&mode=linked");
            tab.EnsureSuccessStatusCode();
            return await tab.Content.ReadAsStringAsync();
        }

        // No reader has reported: the tab says so with Integrations' words.
        var never = await TabAsync();
        Assert.Contains("data-case-wa-reader", never, StringComparison.Ordinal);
        Assert.Contains("No recorded activity", never, StringComparison.Ordinal);

        // One of three readers is current while another is silent and a third has Desktop closed: nothing is shown.
        await Report("alex", true, 0, now);
        await Report("office2", true, 0, now.AddMinutes(-10));
        await Report("office3", false, 0, now);
        Assert.DoesNotContain("data-case-wa-reader", await TabAsync(), StringComparison.Ordinal);

        // Another reader becomes the current one: still nothing.
        await Report("alex", true, 0, now.AddMinutes(-10));
        await Report("office2", true, 0, now);
        Assert.DoesNotContain("data-case-wa-reader", await TabAsync(), StringComparison.Ordinal);
        // None current, one failed: the failed reader's state is shown.
        await Report("office2", false, 0, now);
        await Report("office3", true, 1, now);
        var failed = await TabAsync();
        Assert.Contains("data-case-wa-reader", failed, StringComparison.Ordinal);
        Assert.Contains("Failed", failed, StringComparison.Ordinal);
        Assert.Contains("Could not read 1", failed, StringComparison.Ordinal);

        // None current, none failed: the reader that reported last says why it is not current.
        await Report("office3", true, 0, now.AddMinutes(-10));
        Assert.Contains("WhatsApp Desktop closed", await TabAsync(), StringComparison.Ordinal);
        await Report("office2", true, 0, now.AddMinutes(-10));
        Assert.Contains("WhatsApp connection stale", await TabAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithNoConfiguredReaderTheCasePageReadsNothingOfWhatsApp()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var client = IntakeWebDriver.CreateClient(factory);
        Guid caseId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            caseId = (await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
                new(actor, "wa-case-statements-off", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-3", VehicleRegistration: "XY12ZZZ")),
                CancellationToken.None)).CaseId;
        }

        _ = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?section=files");
        counter.Reset();
        using var page = await client.GetAsync($"/Cases/{caseId:D}?section=files");
        page.EnsureSuccessStatusCode();
        // No WhatsApp table is read while no reader is configured; the statements are named if one ever is.
        Assert.True(WhatsAppStatements(counter) == 0, counter.Describe());
        using var tab = await client.GetAsync($"/Cases/{caseId:D}?handler=WhatsAppTab");
        Assert.Equal(HttpStatusCode.NotFound, tab.StatusCode);
    }

    [Fact]
    public async Task TheCasePageAndItsWhatsAppTabReadTheSameHoweverManyMessagesAreLinked()
    {
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        Guid smallId;
        Guid manyId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
            smallId = (await createCase.ExecuteAsync(
                new(actor, "wa-case-statements-small", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-4", VehicleRegistration: "XY12ZZZ")),
                CancellationToken.None)).CaseId;
            manyId = (await createCase.ExecuteAsync(
                new(actor, "wa-case-statements-many", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Jane Doe", ClaimNumber: "WA-5", VehicleRegistration: "XY12ZZZ")),
                CancellationToken.None)).CaseId;
        }

        await SeedScaleAsync(factory.Services, smallId, 1, 1, "wa-scale-small");
        await SeedScaleAsync(factory.Services, manyId, 5, 12, "wa-scale-many");

        async Task<int> TabStatementsAsync(Guid caseId, string mode)
        {
            counter.Reset();
            using var tab = await client.GetAsync($"/Cases/{caseId:D}?handler=WhatsAppTab&mode={mode}&filter=all");
            tab.EnsureSuccessStatusCode();
            Assert.Contains("data-case-whatsapp-content", await tab.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            return WhatsAppStatements(counter);
        }

        async Task<int> CasePageStatementsAsync(Guid caseId)
        {
            counter.Reset();
            using var page = await client.GetAsync($"/Cases/{caseId:D}?section=files");
            page.EnsureSuccessStatusCode();
            return WhatsAppStatements(counter);
        }

        // Warm every read once, then compare a Case with one linked message and one with sixty.
        foreach (var mode in new[] { "linked", "contact" })
        {
            _ = await TabStatementsAsync(smallId, mode);
            _ = await TabStatementsAsync(manyId, mode);
        }

        _ = await CasePageStatementsAsync(smallId);
        _ = await CasePageStatementsAsync(manyId);
        // The Case page reads the linked count once, and nothing more of WhatsApp.
        var smallPage = await CasePageStatementsAsync(smallId);
        Assert.Equal(1, counter.CountContaining("COUNT(", "[WhatsAppMessageCaseLinks]"));
        Assert.True(await CasePageStatementsAsync(smallId) == smallPage, counter.Describe());
        Assert.True(await CasePageStatementsAsync(manyId) == smallPage, counter.Describe());

        foreach (var mode in new[] { "linked", "contact" })
        {
            var small = await TabStatementsAsync(smallId, mode);
            var many = await TabStatementsAsync(manyId, mode);
            Assert.True(small == many, $"{mode}: {small} statements for one message, {many} for sixty.");
            Assert.True(await TabStatementsAsync(manyId, mode) == many, counter.Describe());
        }
    }

    [Fact]
    public async Task TheLandingPageShowsWhatArrivedAndWhatIsWaitingAndLeavesOutPrivateChats()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);

        var emptyHtml = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
        Assert.Contains(OperatorLabels.WhatsApp.NoChatsYet, emptyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-section=", emptyHtml, StringComparison.Ordinal);

        var caseId = await CreateLandingCaseAsync(factory.Services, "wa-landing");
        var garage = Assert.Single(await SeedLandingChatsAsync(factory.Services, caseId, 1, "wa-landing"));
        var family = Assert.Single(await SeedLandingChatsAsync(
            factory.Services, caseId, 1, "wa-family", WhatsAppAuditCategories.Private));

        var html = WebUtility.HtmlDecode(await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview"));
        Assert.DoesNotContain(family.ChatName, html, StringComparison.Ordinal);
        Assert.DoesNotContain(family.ChatId.ToString("D"), html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, WaitingFigure(html, "suggested"));
        Assert.Equal(1, WaitingFigure(html, "needs"));
        Assert.Equal(1, WaitingFigure(html, "unread"));
        Assert.Matches(@"data-figure=""pictures"">[\s\S]*?<strong class=""wc-act-today"">3</strong>\s*<small class=""wc-act-week"">Last 7 days: 3</small>", html);
        Assert.Matches(@"data-figure=""linked"">[\s\S]*?<strong class=""wc-act-today"">1</strong>\s*<small class=""wc-act-week"">Last 7 days: 1</small>", html);
        Assert.Contains("Showing 1–1 of 1 suggested link", html, StringComparison.Ordinal);
        Assert.Contains("Showing 1 of 1 chats", html, StringComparison.Ordinal);

        // The three pictures sent together are one tile, opening the first in the chat view.
        var tile = Assert.Single(Regex.Matches(html, @"<div class=""gallery-item""[\s\S]*?</li>")).Value;
        Assert.Contains($"data-wa-picture=\"{garage.FirstPictureId:D}\"", tile, StringComparison.Ordinal);
        Assert.Contains($"messageId={garage.FirstPictureId:D}", tile, StringComparison.Ordinal);
        Assert.Contains("3 photos", tile, StringComparison.Ordinal);
        Assert.Contains("Not on office PC", tile, StringComparison.Ordinal);

        var row = Assert.Single(Regex.Matches(html, @"<tr data-linked=[\s\S]*?</tr>")).Value;
        Assert.Contains($"messageId={garage.LinkedMessageId:D}", row, StringComparison.Ordinal);
        Assert.Contains($"/Cases/{caseId:D}", row, StringComparison.Ordinal);

        // Confirm acts on the page and comes back to it, refused or not.
        async Task<string> ConfirmAsync(string expectedVersion)
        {
            var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var response = await client.PostAsync("/WhatsApp?handler=ConfirmContact", new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("chatId", garage.ChatId.ToString("D")),
                new("organizationId", garage.OrganizationId.ToString("D")),
                new("expectedVersion", expectedVersion),
                new("contactName", "Garage contact"),
                new("contactRole", "repairer"),
                new("scope", nameof(WhatsAppChatScope.SuggestedLinks)),
                new("fromOverview", "true"),
                new("operationKey", "wa-landing-confirm-" + expectedVersion)
            ]));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/WhatsApp/Overview", response.Headers.Location?.ToString());
            return WebUtility.HtmlDecode(await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview"));
        }

        Assert.Contains("name=\"fromOverview\" value=\"true\"", html, StringComparison.Ordinal);
        var refused = await ConfirmAsync("7");
        Assert.Contains("Another change was saved first. Refresh and try again.", refused, StringComparison.Ordinal);
        Assert.Equal(1, WaitingFigure(refused, "suggested"));
        var confirmed = await ConfirmAsync("1");
        Assert.Contains("Confirmed Repairer: Garage contact.", confirmed, StringComparison.Ordinal);
        Assert.Equal(0, WaitingFigure(confirmed, "suggested"));
        Assert.Contains(OperatorLabels.WhatsApp.NoSuggestedLinks, confirmed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachWaitingNumberEqualsTheListItOpens()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await CreateLandingCaseAsync(factory.Services, "wa-waiting");
        await SeedLandingChatsAsync(factory.Services, caseId, 6, "wa-waiting");
        await SeedLandingChatsAsync(factory.Services, caseId, 1, "wa-waiting-private", WhatsAppAuditCategories.Private);

        var html = WebUtility.HtmlDecode(await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview"));
        Assert.Contains("Showing 1–5 of 6 suggested links", html, StringComparison.Ordinal);
        Assert.Contains("Showing 5 of 6 chats", html, StringComparison.Ordinal);
        foreach (var (value, rowMark) in new[]
        {
            ("suggested", "data-wa-suggested-row="), ("needs", "data-wa-chat-row="), ("unread", "data-wa-chat-row=")
        })
        {
            var href = Regex.Match(html, $@"<a\b(?=[^>]*data-value=""{value}"")[^>]*href=""([^""]+)""").Groups[1].Value;
            Assert.StartsWith("/WhatsApp?scope=", href, StringComparison.Ordinal);
            var list = await IntakeWebDriver.GetHtmlAsync(client, href);
            Assert.Equal(6, WaitingFigure(html, value));
            Assert.Equal(6, Regex.Count(list, rowMark));
        }
    }

    [Fact]
    public async Task TheLandingPageSendsTheSameStatementsForSixChatsAsForThree()
    {
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await CreateLandingCaseAsync(factory.Services, "wa-statements");

        async Task<int> StatementsAsync()
        {
            counter.Reset();
            _ = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
            return WhatsAppStatements(counter);
        }

        await SeedLandingChatsAsync(factory.Services, caseId, 3, "wa-three");
        _ = await StatementsAsync();
        var three = await StatementsAsync();
        await SeedLandingChatsAsync(factory.Services, caseId, 3, "wa-six");
        var six = await StatementsAsync();
        Assert.True(three > 0 && three == six, $"{three} statements for three chats, {six} for six: {counter.Describe()}");
    }

    [Fact]
    public async Task TheLandingPageCountsUnreadChatsWithoutTheirPageAndRanksNoMessageForALastOne()
    {
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await CreateLandingCaseAsync(factory.Services, "wa-statements-shape");
        await SeedLandingChatsAsync(factory.Services, caseId, 3, "wa-unread-shape");

        // Warm every read once, then read the statements of one request.
        _ = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
        counter.Reset();
        var html = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
        Assert.Equal(3, WaitingFigure(html, "unread"));

        // The unread chats are counted in one statement, and no page of them is read.
        Assert.Equal(1, counter.CountContaining("COUNT(*)", "[UnreadCount] <> 0"));
        Assert.Equal(0, counter.CountContaining("[UnreadCount] <> 0", "OFFSET"));
        // Each chat's last message is read by one seek: no statement ranks the retained messages.
        Assert.True(counter.CountContaining("[WhatsAppChats]", "ROW_NUMBER()") == 0, counter.Describe());
    }

    [Fact]
    public async Task AFailedReadOfTheLandingPageSaysSoAndTheOtherHalfStillShows()
    {
        var reads = new FailingReads();
        using var baseFactory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: reads);
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var caseId = await CreateLandingCaseAsync(factory.Services, "wa-failed");
        await SeedLandingChatsAsync(factory.Services, caseId, 1, "wa-failed");

        reads.Fails = text => text.Contains("[LinkedAtUtc] >= ", StringComparison.Ordinal);
        var noActivity = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
        Assert.Equal(1, WaitingFigure(noActivity, "suggested"));
        Assert.DoesNotContain("data-figure=", noActivity, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Count(noActivity, Regex.Escape(OperatorLabels.WhatsApp.MessagesNotLoaded)));

        reads.Fails = text => text.Contains("COUNT(", StringComparison.Ordinal)
            && text.Contains("[WhatsAppChatContactLinks]", StringComparison.Ordinal);
        var noWaiting = await IntakeWebDriver.GetHtmlAsync(client, "/WhatsApp/Overview");
        Assert.DoesNotContain("wc-queue-val", noWaiting, StringComparison.Ordinal);
        Assert.Contains("data-figure=\"pictures\"", noWaiting, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Count(noWaiting, Regex.Escape(OperatorLabels.WhatsApp.MessagesNotLoaded)));
    }

    /// <summary>Fails the queries a test names.</summary>
    private sealed class FailingReads : DbCommandInterceptor
    {
        public Func<string, bool>? Fails { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            Fails?.Invoke(command.CommandText) == true
                ? throw new InvalidOperationException("The test fails this read.")
                : ValueTask.FromResult(result);
    }

    private static int WaitingFigure(string html, string value) =>
        int.Parse(
            Regex.Match(html, $@"data-value=""{value}""[\s\S]*?<strong class=""wc-queue-val"">(\d+)</strong>").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Guid> CreateLandingCaseAsync(IServiceProvider services, string key)
    {
        await using var scope = services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ICreateManualCase>().ExecuteAsync(
            new(ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]), key, "QDOS",
                CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: key, VehicleRegistration: "XY12ZZZ")),
            CancellationToken.None)).CaseId;
    }

    private sealed record LandingChat(
        Guid ChatId, string ChatName, Guid OrganizationId, Guid FirstPictureId, Guid LinkedMessageId);

    /// <summary>
    /// Unread chats, each with a suggested Repairer, three pictures sent
    /// together that no office PC holds, and a message linked to the Case.
    /// </summary>
    private static async Task<IReadOnlyList<LandingChat>> SeedLandingChatsAsync(
        IServiceProvider services, Guid caseId, int chats, string key, string? category = null)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var seeded = new List<LandingChat>();
        for (var number = 1; number <= chats; number++)
        {
            var chat = new WhatsAppChatEntity
            {
                Id = Guid.NewGuid(),
                ChatJid = $"{key}-{number}@g.us",
                DisplayName = $"Garage {key} {number}",
                IsGroup = true,
                UnreadCount = 1,
                LastActivityUtc = At,
                AuditSeedCategory = category,
                UpdatedAtUtc = At
            };
            var organization = new OrganizationEntity
            {
                Id = Guid.NewGuid(), Name = $"Contact {key} {number}", Role = "repairer", Active = true, Version = 0
            };
            context.AddRange(chat, organization);
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chat.Id,
                OrganizationId = organization.Id,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = WhatsAppLinkEvidence.Phone,
                EvidenceSummary = "phone=447700900310",
                CreatedAtUtc = At,
                OperationKey = $"{key}-suggested-{number}",
                Version = 1
            });

            RetainedWhatsAppMessageEntity Add(string name, int seconds, string type)
            {
                var message = new RetainedWhatsAppMessageEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = chat.Id,
                    ProviderMessageId = $"{key}-{number}-{name}",
                    SenderDisplayName = "Sam",
                    TimestampUtc = At.AddMinutes(-10).AddSeconds(seconds),
                    MessageType = type,
                    Body = type == "chat" ? "Here is the car" : null,
                    FileName = type == "image" ? $"{name}.jpg" : null,
                    MimeType = type == "image" ? "image/jpeg" : null,
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = At,
                    UpdatedAtUtc = At
                };
                context.Add(message);
                return message;
            }

            var first = Add("one", 0, "image");
            Add("two", 5, "image");
            Add("three", 10, "image");
            var linked = Add("words", 20, "chat");
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(),
                MessageId = linked.Id,
                CaseId = caseId,
                LinkedByActor = "staff-1",
                LinkedAtUtc = At.AddMinutes(-5),
                LinkReason = "staff",
                OperationKey = $"{key}-linked-{number}"
            });
            seeded.Add(new(chat.Id, chat.DisplayName, organization.Id, first.Id, linked.Id));
        }

        await context.SaveChangesAsync();
        return seeded;
    }

    /// <summary>
    /// Every WhatsApp table, by its bracketed name. A column of another table may
    /// carry the name too (WorkflowConfigurations holds WhatsAppRetentionDays), so a
    /// prefix match is not enough.
    /// </summary>
    private static readonly string[] WhatsAppTables =
    [
        "WhatsAppBridgeStates", "WhatsAppIdentityMappings", "WhatsAppChats", "WhatsAppGroupParticipants",
        "WhatsAppChatContactLinks", "RetainedWhatsAppMessages", "WhatsAppMessageReaderObservations",
        "WhatsAppMediaReaderObservations", "WhatsAppMessageReceipts", "WhatsAppMessageCaseLinks"
    ];

    /// <summary>Every statement that reads a WhatsApp table.</summary>
    private static int WhatsAppStatements(SqlStatementCounter counter) =>
        counter.CountMatching(text => WhatsAppTables.Any(table => text.Contains($"[{table}]", StringComparison.Ordinal)));

    /// <summary>
    /// Chats confirmed to the Principal every test Case names, each with the
    /// same mix of messages in and out (with receipts, reactions and edits),
    /// all linked to the Case.
    /// </summary>
    private static async Task SeedScaleAsync(
        IServiceProvider services, Guid caseId, int chats, int messagesPerChat, string key)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var ids = new List<Guid>();
        var receipts = new List<WhatsAppMessageReceiptEntity>();
        for (var chatNumber = 1; chatNumber <= chats; chatNumber++)
        {
            var chat = new WhatsAppChatEntity
            {
                Id = Guid.NewGuid(),
                ChatJid = $"{key}-{chatNumber}@g.us",
                DisplayName = $"Garage {key} {chatNumber}",
                IsGroup = true,
                UpdatedAtUtc = At
            };
            context.Add(chat);
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = chat.Id,
                OrganizationId = principal.OrganizationId,
                State = WhatsAppLinkStates.Confirmed,
                EvidenceKind = WhatsAppLinkEvidence.Staff,
                CreatedAtUtc = At,
                OperationKey = $"{key}-link-{chatNumber}",
                Version = 1
            });
            for (var messageNumber = 1; messageNumber <= messagesPerChat; messageNumber++)
            {
                var fromMe = messageNumber % 2 == 0;
                var message = new RetainedWhatsAppMessageEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = chat.Id,
                    ProviderMessageId = $"{key}-{chatNumber}-{messageNumber}",
                    FromMe = fromMe,
                    TimestampUtc = At.AddMinutes(messageNumber),
                    MessageType = "chat",
                    Body = $"Message {messageNumber}",
                    AckStatus = fromMe ? 3 : null,
                    LatestEditTimestampUtc = messageNumber % 3 == 0 ? At.AddMinutes(messageNumber + 1) : null,
                    ReactionsJson = messageNumber % 4 == 0
                        ? """[{"senderJid":"447700900401@s.whatsapp.net","emoji":"+1","timestampUtc":"2031-05-06T10:31:00Z"}]"""
                        : null,
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = At,
                    UpdatedAtUtc = At
                };
                context.Add(message);
                ids.Add(message.Id);
                if (fromMe)
                {
                    receipts.Add(new WhatsAppMessageReceiptEntity
                    {
                        MessageId = message.Id, ReceiverJid = $"{key}-{chatNumber}@g.us", ReceiverDisplayName = "Someone",
                        DeliveredAtUtc = At.AddMinutes(messageNumber).AddSeconds(5), ReadAtUtc = At.AddMinutes(messageNumber).AddSeconds(30)
                    });
                }
            }
        }

        context.AddRange(receipts);
        await context.SaveChangesAsync();

        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        await scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
            new WhatsAppManualCaseLink(actor, caseId, ids, null, $"{key}-links"),
            CancellationToken.None);
    }

    private static async Task SetContactLinkStateAsync(IServiceProvider services, Guid chatId, string state)
    {
        await using var scope = services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
        await context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.ChatId == chatId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.State, state));
    }

    private static string ExtractAntiforgery(string html)
    {
        var match = Regex.Match(html, """name="__RequestVerificationToken"[^>]*value="([^"]+)""");
        Assert.True(match.Success, "Antiforgery token not found.");
        return match.Groups[1].Value;
    }

    internal static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string userName, string password)
    {
        var client = IntakeWebDriver.CreateClient(factory);
        using var getSignIn = await client.GetAsync("/Account/SignIn");
        getSignIn.EnsureSuccessStatusCode();
        var token = ExtractAntiforgery(await getSignIn.Content.ReadAsStringAsync());
        using var post = await client.PostAsync(
            "/Account/SignIn",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("UserName", userName),
                new KeyValuePair<string, string>("Password", password)
            ]));
        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        return client;
    }

    [Theory]
    [InlineData("audit", "audit=contact_details", "Matched in audit by contact details")]
    [InlineData("audit", "audit=mail", "Matched in audit by e-mail history")]
    [InlineData("audit", "audit=messages", "Matched in audit by message history")]
    [InlineData("audit", "audit=name_only", "Matched in audit by chat name")]
    [InlineData(WhatsAppLinkEvidence.Phone, "phone=447700900412", "Matched by phone (447700900412)")]
    [InlineData(WhatsAppLinkEvidence.SharedMembers, "shared_members=2", "Matched by shared group members (2)")]
    [InlineData(WhatsAppLinkEvidence.VerifiedBusinessName, "verified_business_name=OAKWOOD", "Matched by verified business name")]
    [InlineData(WhatsAppLinkEvidence.Name, "name=OAKWOOD", "Matched by chat name")]
    public void SuggestionEvidenceMapsEveryEvidenceKindToOperatorWords(string kind, string summary, string expected)
    {
        Assert.Equal(expected, OperatorLabels.WhatsApp.SuggestionEvidence(kind, summary));
    }

    [Fact]
    public void ShowingSuggestedLinksRangeFormatsZeroSingularAndPagedRanges()
    {
        Assert.Equal(string.Empty, OperatorLabels.WhatsApp.ShowingSuggestedLinksRange(0, 0, 0));
        Assert.Equal("Showing 1–1 of 1 suggested link", OperatorLabels.WhatsApp.ShowingSuggestedLinksRange(0, 1, 1));
        Assert.Equal("Showing 1–6 of 6 suggested links", OperatorLabels.WhatsApp.ShowingSuggestedLinksRange(0, 6, 6));
        Assert.Equal("Showing 51–62 of 62 suggested links", OperatorLabels.WhatsApp.ShowingSuggestedLinksRange(50, 12, 62));
    }

    [Fact]
    public async Task SuggestedLinksTabListsOneRowPerSuggestionStrongestFirstAndLetsEveryStaffRoleDecide()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        // Empty state: sixth tab sits after Direct, shows "No suggested links." and omits the footer entirely.
        using var emptyRes = await client.GetAsync("/WhatsApp?scope=SuggestedLinks");
        emptyRes.EnsureSuccessStatusCode();
        var emptyHtml = await emptyRes.Content.ReadAsStringAsync();
        var scopeStrip = Regex.Match(emptyHtml, """<nav class="wa-scope-tabs".*?</nav>""", RegexOptions.Singleline).Value;
        var directIdx = scopeStrip.IndexOf(">Direct</a>", StringComparison.Ordinal);
        var suggestedIdx = scopeStrip.IndexOf(">Suggested links</a>", StringComparison.Ordinal);
        Assert.True(directIdx >= 0 && suggestedIdx > directIdx, scopeStrip);
        Assert.Matches(@"<a\b[^>]*aria-current=""page""[^>]*>Suggested links</a>", scopeStrip);
        Assert.Contains(OperatorLabels.WhatsApp.NoSuggestedLinks, emptyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-chat-pager", emptyHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Showing 0", emptyHtml, StringComparison.Ordinal);

        const string broadmoorJid = "120363043077428401@g.us";
        const string hartwellJid = "120363043077428402@g.us";
        const string alderJid = "120363043077428403@g.us";
        const string paulDirectJid = "447700900421@s.whatsapp.net";
        const string ppsJid = "447700900420@s.whatsapp.net";

        Guid hartwellChatId;
        Guid ppsChatId;
        Guid broadmoorOrgId;
        Guid hartwellRepairerId;
        Guid alderCommercialId;
        Guid verifiedDirectOrgId;
        Guid premierClaimsId;
        Guid ppsClaimsId;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
            await store.ApplyBatchAsync("default",
                new(
                    Guid.NewGuid(), false, At,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, At, 1),
                    null,
                    [
                        new WhatsAppChatInput(broadmoorJid, "Collision Engineers | Broadmoor", true, null, null, null, null, null, false, At, 0, 0, null, false, false),
                        new WhatsAppChatInput(hartwellJid, "Hartwell Motor Group | Repairs", true, null, null, null, null, null, false, At.AddMinutes(3), 0, 0, null, false, false),
                        new WhatsAppChatInput(alderJid, "Alder Bodyshop / Collision Engineers", true, null, null, null, null, null, false, At.AddMinutes(1), 0, 0, null, false, false),
                        new WhatsAppChatInput(paulDirectJid, "Paul Mandy", false, null, null, null, null, null, false, At.AddMinutes(4), 0, 0, null, false, false),
                        new WhatsAppChatInput(ppsJid, "PPS Claims", false, null, null, null, null, null, false, At.AddMinutes(2), 0, 0, null, false, false)
                    ],
                    null, null, null, null, null),
                WhatsAppOwnNumbers.None, At, CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var principal = await SeededPrincipals.QdosAsync(context);
            var broadmoorChatId = await context.Set<WhatsAppChatEntity>().Where(c => c.ChatJid == broadmoorJid).Select(c => c.Id).SingleAsync();
            hartwellChatId = await context.Set<WhatsAppChatEntity>().Where(c => c.ChatJid == hartwellJid).Select(c => c.Id).SingleAsync();
            var alderChatId = await context.Set<WhatsAppChatEntity>().Where(c => c.ChatJid == alderJid).Select(c => c.Id).SingleAsync();
            var paulDirectChatId = await context.Set<WhatsAppChatEntity>().Where(c => c.ChatJid == paulDirectJid).Select(c => c.Id).SingleAsync();
            ppsChatId = await context.Set<WhatsAppChatEntity>().Where(c => c.ChatJid == ppsJid).Select(c => c.Id).SingleAsync();

            Guid AddOrg(string name, string role)
            {
                var id = Guid.NewGuid();
                context.Add(new OrganizationEntity { Id = id, Name = name, Role = role, Active = true, Version = 0 });
                return id;
            }

            broadmoorOrgId = AddOrg("Broadmoor Law", "claim_source");
            hartwellRepairerId = AddOrg("Hartwell Repair Centre", "repairer");
            var alderExistingId = AddOrg("Alder Existing Repairer", "repairer");
            alderCommercialId = AddOrg("Alder Commercial Ltd", "repairer");
            verifiedDirectOrgId = AddOrg("Oakwood Direct Repairs", "repairer");
            premierClaimsId = AddOrg("Premier Claim Services", "claim_source");
            ppsClaimsId = AddOrg("PPS Claims Ltd", "claim_source");
            var dismissedOrgId = AddOrg("Dismissed Claims", "claim_source");

            void AddLink(Guid cid, Guid oid, string state, string kind, string? summary, string key) =>
                context.Add(new WhatsAppChatContactLinkEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = cid,
                    OrganizationId = oid,
                    State = state,
                    EvidenceKind = kind,
                    EvidenceSummary = summary,
                    CreatedAtUtc = At,
                    OperationKey = key,
                    Version = 1
                });

            AddLink(broadmoorChatId, broadmoorOrgId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Phone, "phone=447700900310", "sl-broadmoor");
            // Confirmed Principal + suggested Repairer: must appear and offer Confirm + Dismiss.
            AddLink(hartwellChatId, principal.OrganizationId, WhatsAppLinkStates.Confirmed, WhatsAppLinkEvidence.Staff, null, "sl-hartwell-conf");
            AddLink(hartwellChatId, hartwellRepairerId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.SharedMembers, "shared_members=2", "sl-hartwell-sug");
            // Confirmed Repairer + suggested Repairer: role taken, no Confirm.
            AddLink(alderChatId, alderExistingId, WhatsAppLinkStates.Confirmed, WhatsAppLinkEvidence.Staff, null, "sl-alder-conf");
            AddLink(alderChatId, alderCommercialId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Name, "name=ALDER", "sl-alder-sug");
            // Direct chat matched by verified business name: ranks in the live name tier ahead of audit rows.
            AddLink(paulDirectChatId, verifiedDirectOrgId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.VerifiedBusinessName, "verified_business_name=OAKWOODDIRECTREPAIRS", "sl-paul-vbn");
            // Two suggestions + one dismissed on the same chat.
            AddLink(ppsChatId, premierClaimsId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=contact_details", "sl-pps-1");
            AddLink(ppsChatId, ppsClaimsId, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=messages", "sl-pps-2");
            AddLink(ppsChatId, dismissedOrgId, WhatsAppLinkStates.Dismissed, WhatsAppLinkEvidence.Phone, "phone=447700900420", "sl-pps-dis");
            await context.SaveChangesAsync();
        }

        // Administrator view: 6 rows, strongest evidence first (including verified business name ahead of audit), two rows for PPS Claims, role-taken conflict without Confirm.
        using var listRes = await client.GetAsync("/WhatsApp?scope=SuggestedLinks");
        listRes.EnsureSuccessStatusCode();
        var listHtml = WebUtility.HtmlDecode(await listRes.Content.ReadAsStringAsync());
        Assert.Contains("Showing 1–6 of 6 suggested links", listHtml, StringComparison.Ordinal);
        Assert.Contains("Matched by verified business name", listHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Dismissed Claims", listHtml, StringComparison.Ordinal);

        var renderedOrgs = Regex.Matches(listHtml, @"data-wa-suggested-org=""([0-9a-f-]+)""", RegexOptions.IgnoreCase)
            .Select(m => Guid.Parse(m.Groups[1].Value))
            .ToArray();
        Assert.Equal([broadmoorOrgId, hartwellRepairerId, alderCommercialId, verifiedDirectOrgId, premierClaimsId, ppsClaimsId], renderedOrgs);
        Assert.Equal(2, Regex.Count(listHtml, $@"data-wa-suggested-row=""{ppsChatId:D}"""));
        Assert.Contains($"data-wa-suggested-confirm=\"{hartwellRepairerId:D}\"", listHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-dismiss=\"{hartwellRepairerId:D}\"", listHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-suggested-confirm=\"{alderCommercialId:D}\"", listHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-dismiss=\"{alderCommercialId:D}\"", listHtml, StringComparison.Ordinal);
        Assert.Contains("Unlink existing Repairer first.", listHtml, StringComparison.Ordinal);

        // Single matching suggestion uses singular footer wording with en dash.
        using var singleRes = await client.GetAsync("/WhatsApp?scope=SuggestedLinks&search=Broadmoor");
        singleRes.EnsureSuccessStatusCode();
        var singleHtml = WebUtility.HtmlDecode(await singleRes.Content.ReadAsStringAsync());
        Assert.Contains("Showing 1–1 of 1 suggested link", singleHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("1 suggested links", singleHtml, StringComparison.Ordinal);

        // Paging with chatSkip preserves scope and shows Previous + offset range; an out-of-range offset clamps to the last non-empty page.
        using var pagedRes = await client.GetAsync("/WhatsApp?scope=SuggestedLinks&chatSkip=2");
        pagedRes.EnsureSuccessStatusCode();
        var pagedHtml = WebUtility.HtmlDecode(await pagedRes.Content.ReadAsStringAsync());
        Assert.Contains("Showing 3–6 of 6 suggested links", pagedHtml, StringComparison.Ordinal);
        Assert.Contains(">Previous</a>", pagedHtml, StringComparison.Ordinal);

        using var staleSkipRes = await client.GetAsync("/WhatsApp?scope=SuggestedLinks&chatSkip=50");
        staleSkipRes.EnsureSuccessStatusCode();
        var staleSkipHtml = WebUtility.HtmlDecode(await staleSkipRes.Content.ReadAsStringAsync());
        Assert.Contains("Showing 1–6 of 6 suggested links", staleSkipHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.NoSuggestedLinks, staleSkipHtml, StringComparison.Ordinal);

        // Confirm from Suggested links row preserves scope=SuggestedLinks and removes the row.
        var confirmToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var confirmRes = await client.PostAsync(
            "/WhatsApp?handler=ConfirmContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", confirmToken),
                new KeyValuePair<string, string>("chatId", hartwellChatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", hartwellRepairerId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("contactName", "Hartwell Repair Centre"),
                new KeyValuePair<string, string>("contactRole", "repairer"),
                new KeyValuePair<string, string>("scope", WhatsAppChatScope.SuggestedLinks.ToString()),
                new KeyValuePair<string, string>("operationKey", "sl-confirm-hartwell")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, confirmRes.StatusCode);
        var confirmLocation = confirmRes.Headers.Location?.ToString() ?? string.Empty;
        Assert.Contains("scope=SuggestedLinks", confirmLocation, StringComparison.OrdinalIgnoreCase);

        using var afterConfirmRes = await client.GetAsync(confirmLocation);
        afterConfirmRes.EnsureSuccessStatusCode();
        var afterConfirmHtml = WebUtility.HtmlDecode(await afterConfirmRes.Content.ReadAsStringAsync());
        Assert.Contains("Confirmed Repairer: Hartwell Repair Centre.", afterConfirmHtml, StringComparison.Ordinal);
        Assert.Contains("Showing 1–5 of 5 suggested links", afterConfirmHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-suggested-org=\"{hartwellRepairerId:D}\"", afterConfirmHtml, StringComparison.Ordinal);

        // Dismiss the sole row at chatSkip=4 (5→4 total): redirect clamps stale chatSkip back to page 1 rather than showing a false empty state.
        var dismissToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var dismissRes = await client.PostAsync(
            "/WhatsApp?handler=DismissContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", dismissToken),
                new KeyValuePair<string, string>("chatId", ppsChatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", ppsClaimsId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("scope", WhatsAppChatScope.SuggestedLinks.ToString()),
                new KeyValuePair<string, string>("chatSkip", "4"),
                new KeyValuePair<string, string>("operationKey", "sl-dismiss-pps")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, dismissRes.StatusCode);
        var dismissLocation = dismissRes.Headers.Location?.ToString() ?? string.Empty;
        Assert.Contains("scope=SuggestedLinks", dismissLocation, StringComparison.OrdinalIgnoreCase);

        using var afterDismissRes = await client.GetAsync(dismissLocation);
        afterDismissRes.EnsureSuccessStatusCode();
        var afterDismissHtml = WebUtility.HtmlDecode(await afterDismissRes.Content.ReadAsStringAsync());
        Assert.Contains("Suggested link dismissed.", afterDismissHtml, StringComparison.Ordinal);
        Assert.Contains("Showing 1–4 of 4 suggested links", afterDismissHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.NoSuggestedLinks, afterDismissHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-suggested-org=\"{ppsClaimsId:D}\"", afterDismissHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-org=\"{premierClaimsId:D}\"", afterDismissHtml, StringComparison.Ordinal);

        // An Engineer sees Confirm and Dismiss on every row, the Unlink existing text where the role is taken,
        // and their own dismissal succeeds and removes the row.
        using var engFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:office1:Token", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme));
        });
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-suggested-engineer", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        }

        using var engClient = await SignInAsync(engFactory, "wa-suggested-engineer", "Password-1");
        using var engPage = await engClient.GetAsync("/WhatsApp?scope=SuggestedLinks");
        engPage.EnsureSuccessStatusCode();
        var engRawHtml = await engPage.Content.ReadAsStringAsync();
        var engHtml = WebUtility.HtmlDecode(engRawHtml);
        Assert.Contains("Showing 1–4 of 4 suggested links", engHtml, StringComparison.Ordinal);
        Assert.Contains("Unlink existing Repairer first.", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-confirm=\"{broadmoorOrgId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-confirm=\"{premierClaimsId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-dismiss=\"{broadmoorOrgId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-dismiss=\"{alderCommercialId:D}\"", engHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-suggested-confirm=\"{alderCommercialId:D}\"", engHtml, StringComparison.Ordinal);

        var engToken = ExtractAntiforgery(engRawHtml);
        using var engDismiss = await engClient.PostAsync(
            "/WhatsApp?handler=DismissContact",
            new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("__RequestVerificationToken", engToken),
                new KeyValuePair<string, string>("chatId", ppsChatId.ToString("D")),
                new KeyValuePair<string, string>("organizationId", premierClaimsId.ToString("D")),
                new KeyValuePair<string, string>("expectedVersion", "1"),
                new KeyValuePair<string, string>("scope", WhatsAppChatScope.SuggestedLinks.ToString()),
                new KeyValuePair<string, string>("operationKey", "sl-eng-dismiss")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engDismiss.StatusCode);
        var engDismissLocation = engDismiss.Headers.Location?.ToString() ?? string.Empty;
        Assert.Contains("scope=SuggestedLinks", engDismissLocation, StringComparison.OrdinalIgnoreCase);

        using var afterEngDismissRes = await engClient.GetAsync(engDismissLocation);
        afterEngDismissRes.EnsureSuccessStatusCode();
        var afterEngDismissHtml = WebUtility.HtmlDecode(await afterEngDismissRes.Content.ReadAsStringAsync());
        Assert.Contains("Suggested link dismissed.", afterEngDismissHtml, StringComparison.Ordinal);
        Assert.Contains("Showing 1–3 of 3 suggested links", afterEngDismissHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-suggested-org=\"{premierClaimsId:D}\"", afterEngDismissHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-suggested-org=\"{broadmoorOrgId:D}\"", afterEngDismissHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void WhatsAppV64LabelFormattersCoverApprovedWordingAndPluralForms()
    {
        Assert.Equal(
            "Recorded on the Case with channel WhatsApp. Briefly claims the Case edit lease and refuses if a colleague is editing or the Case is not Not ready with due work scheduled.",
            OperatorLabels.WhatsApp.RecordChaseLeaseHint);
        Assert.Equal(
            "A manual chase can be recorded only while a case is Not ready.",
            Pegasus.Core.Tasks.RecordManualCaseChase.NotReadyRefusal);
        Assert.Equal(
            "A query can be opened only once the report is sent.",
            Pegasus.Core.Lifecycle.CaseQueryRules.ReportNotSentRefusal);
        Assert.Equal(
            "QDOS26214 is currently being edited by Sarah Patel. Try again once they finish.",
            OperatorLabels.CaseCurrentlyBeingEdited("QDOS26214", "Sarah Patel"));

        var (partialMark, partialWarn) = OperatorLabels.WhatsApp.MarkOutcomeNotice(
            WhatsAppTriageDecision.NoCaseNeeded,
            [
                new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked),
                new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked),
                new(Guid.NewGuid(), WhatsAppMarkOutcome.StandsLinked)
            ]);
        Assert.True(partialWarn);
        Assert.Equal("Marked 2 messages as No Case needed. Left unchanged: 1 stands linked to a Case.", partialMark);

        var (alreadyMarked, alreadyWarn) = OperatorLabels.WhatsApp.MarkOutcomeNotice(
            WhatsAppTriageDecision.NoCaseNeeded,
            [new(Guid.NewGuid(), WhatsAppMarkOutcome.AlreadyMarked)]);
        Assert.False(alreadyWarn);
        Assert.Equal("Already marked as No Case needed; nothing changed.", alreadyMarked);

        var (mixedDeleted, mixedDeletedWarning) = OperatorLabels.WhatsApp.MarkOutcomeNotice(
            WhatsAppTriageDecision.NoCaseNeeded,
            [new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked), new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked),
             new(Guid.NewGuid(), WhatsAppMarkOutcome.StandsLinked), new(Guid.NewGuid(), WhatsAppMarkOutcome.Revoked)]);
        Assert.True(mixedDeletedWarning);
        Assert.Equal("Marked 2 messages as No Case needed. Left unchanged: 1 stands linked to a Case, 1 message deleted.", mixedDeleted);
        var (pluralDeleted, pluralDeletedWarning) = OperatorLabels.WhatsApp.MarkOutcomeNotice(
            WhatsAppTriageDecision.NoCaseNeeded,
            [new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked), new(Guid.NewGuid(), WhatsAppMarkOutcome.Revoked),
             new(Guid.NewGuid(), WhatsAppMarkOutcome.Revoked)]);
        Assert.True(pluralDeletedWarning);
        Assert.Equal("Marked 1 message as No Case needed. Left unchanged: 2 messages deleted.", pluralDeleted);

        var (preMark, preWarn) = OperatorLabels.WhatsApp.MarkOutcomeNotice(
            WhatsAppTriageDecision.PrePegasusCase,
            [new(Guid.NewGuid(), WhatsAppMarkOutcome.Marked)]);
        Assert.False(preWarn);
        Assert.Equal("Marked 1 message as Pre-Pegasus.", preMark);

        var (partialFile, fileWarn) = OperatorLabels.WhatsApp.FileToCaseOutcomeNotice(
            "QDOS26214",
            [
                new(Guid.NewGuid(), WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Image, Guid.NewGuid(), null, "a.jpg"),
                new(Guid.NewGuid(), WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Image, Guid.NewGuid(), null, "b.jpg"),
                new(Guid.NewGuid(), WhatsAppReadyFileState.Filed, WhatsAppFileTarget.Document, Guid.NewGuid(), null, "est.pdf"),
                new(Guid.NewGuid(), WhatsAppReadyFileState.NotOnOfficePc, null, null, null, "IMG-20261202-WA0019.jpg")
            ]);
        Assert.True(fileWarn);
        Assert.Equal(
            "2 files filed to Images, 1 file filed to Documents on QDOS26214. 1 file was not filed: IMG-20261202-WA0019.jpg (Not on office PC).",
            partialFile);

        var midBatch = OperatorLabels.WhatsApp.FileToCaseMidBatchStopNotice(
            "QDOS26214",
            1,
            2,
            "QDOS26214 is currently being edited by Sarah Patel. Try again once they finish.");
        Assert.Equal(
            "Filed 1 of 2 files to QDOS26214 before the edit session ended (QDOS26214 is currently being edited by Sarah Patel. Try again once they finish). Retry files only the remaining file.",
            midBatch);

        var caseId = Guid.NewGuid();
        var dueWork = new CaseDueWork(
            CaseId: caseId, Reference: "QDOS26214", MissingMaterialReason: "Missing items",
            DueBy: DateOnly.FromDateTime(At.UtcDateTime.AddDays(3)), State: CaseDueWorkState.Scheduled,
            NextChaseAtUtc: null, HeldAtUtc: null, RemainingChaseInterval: null,
            MostRecentChannel: null, MostRecentOutcome: null, MostRecentNote: null, Version: 0);
        var notReadyWorkflow = new CaseWorkflowRecord(
            CaseId: caseId,
            Identity: new CaseIdentity(CaseId: caseId, PrincipalCode: "QDOS", Year: 2026, Sequence: 214, Reference: "QDOS26214"),
            State: CaseLifecycleState.NotReady, AssignedEngineerId: null, ReportApproval: null,
            ReportSentEvidence: null, DueWork: dueWork, ClosureOutcome: null,
            OriginalCaseId: null, ReplacementCaseId: null, Version: 1);
        Assert.Equal(
            "QDOS26214 · Not ready (due work scheduled)",
            OperatorLabels.WhatsApp.ChaseCaseOptionLabel("QDOS26214", notReadyWorkflow));
        Assert.Equal(
            "QDOS26214 · Not ready (report not sent)",
            OperatorLabels.WhatsApp.QueryCaseOptionLabel("QDOS26214", notReadyWorkflow));
        Assert.Equal(
            "QDOS26214 · Open (Not ready)",
            OperatorLabels.WhatsApp.FileCaseOptionLabel("QDOS26214", notReadyWorkflow));
    }

    [Fact]
    public async Task WhatsAppViewerStaffActionsCoverMarkFileChaseQueryRefusalsAndEngineerParity()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, triageId, keptInboundId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var pdfId = await SeedReadyPdfAsync(factory.Services, "wa-v64-pdf");
        var uncachedId = await SeedUnheldMediaAsync(factory.Services, "wa-v64-uncached", cachedOnOfficePc: false, hashChar: 'D');
        var chatter1Id = await SeedTextMessageAsync(factory.Services, "wa-v64-chatter-1");
        var chatter2Id = await SeedTextMessageAsync(factory.Services, "wa-v64-chatter-2");
        var prePegasusId = await SeedTextMessageAsync(factory.Services, "wa-v64-prepegasus");
        var unlinkedImageId = await SeedReadyImageAsync(factory.Services, "wa-v64-unlinked-img", "image/png");
        var engImageId = await SeedReadyImageAsync(factory.Services, "wa-v64-eng-img", "image/png");

        Guid chatId;
        Guid outboundChase1Id;
        Guid outboundChase2Id;
        Guid engOutboundChaseId;
        Guid engInboundQueryId;
        Guid closedCaseId;
        Guid heldCaseId;
        string inspectionRef;
        Guid colleagueId;

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
            var closed = await createCase.ExecuteAsync(
                new(actor, "wa-v64-closed", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Closed One", ClaimNumber: "V64-C", VehicleRegistration: "AB12CDE")),
                CancellationToken.None);
            closedCaseId = closed.CaseId;
            var held = await createCase.ExecuteAsync(
                new(actor, "wa-v64-held", "QDOS", CaseType.Inspection,
                    new(ClaimantName: "Held One", ClaimNumber: "V64-H", VehicleRegistration: "AB12CDF")),
                CancellationToken.None);
            heldCaseId = held.CaseId;

            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var colleague = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "s.patel", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(colleague, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(colleague, StaffRole.Administrator.ToString())).Succeeded);
            colleagueId = colleague.Id;

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
            chatId = chat.Id;
            inspectionRef = (await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None))!.Identity.Reference;

            await context.CaseWorkflows
                .Where(w => w.CaseId == closedCaseId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.State, nameof(CaseLifecycleState.PrincipalCancelled)));
            await context.CaseWorkflows
                .Where(w => w.CaseId == heldCaseId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.State, nameof(CaseLifecycleState.Held)));

            var due = await context.CaseDueWork.SingleOrDefaultAsync(d => d.CaseId == inspectionId);
            if (due is null)
            {
                due = new CaseDueWorkEntity { CaseId = inspectionId, MissingMaterialReason = "Waiting for estimate", State = nameof(CaseDueWorkState.Scheduled) };
                context.CaseDueWork.Add(due);
            }
            due.State = nameof(CaseDueWorkState.Scheduled);
            due.NextChaseAtUtc = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1);
            var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(10);
            outboundChase1Id = Guid.NewGuid();
            outboundChase2Id = Guid.NewGuid();
            engOutboundChaseId = Guid.NewGuid();
            engInboundQueryId = Guid.NewGuid();
            context.AddRange(
                new RetainedWhatsAppMessageEntity
                {
                    Id = outboundChase1Id, ChatId = chatId, ProviderMessageId = "wa-v64-out-1",
                    FromMe = true, TimestampUtc = now, MessageType = "chat", Body = "Chased repairer for estimate",
                    TriageDisposition = "Undecided", RetainedAtUtc = now, UpdatedAtUtc = now
                },
                new RetainedWhatsAppMessageEntity
                {
                    Id = outboundChase2Id, ChatId = chatId, ProviderMessageId = "wa-v64-out-2",
                    FromMe = true, TimestampUtc = now.AddSeconds(10), MessageType = "chat", Body = "Second outbound chase",
                    TriageDisposition = "Undecided", RetainedAtUtc = now, UpdatedAtUtc = now
                },
                new RetainedWhatsAppMessageEntity
                {
                    Id = engOutboundChaseId, ChatId = chatId, ProviderMessageId = "wa-v64-eng-out",
                    FromMe = true, TimestampUtc = now.AddSeconds(20), MessageType = "chat", Body = "Engineer outbound chase",
                    TriageDisposition = "Undecided", RetainedAtUtc = now, UpdatedAtUtc = now
                },
                new RetainedWhatsAppMessageEntity
                {
                    Id = engInboundQueryId, ChatId = chatId, ProviderMessageId = "wa-v64-eng-in",
                    FromMe = false, SenderDisplayName = "Chloe Norris", TimestampUtc = now.AddSeconds(30), MessageType = "chat",
                    Body = "Valuation query from yard", TriageDisposition = "Undecided", RetainedAtUtc = now, UpdatedAtUtc = now
                });
            await context.SaveChangesAsync();

            var linker = scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>();
            await linker.ExecuteAsync(
                new(actor, inspectionId, [keptInboundId, pdfId, uncachedId, outboundChase1Id, outboundChase2Id, engImageId, engOutboundChaseId, engInboundQueryId], "v64 seed", "wa-v64-link-ins"),
                CancellationToken.None);
            await linker.ExecuteAsync(
                new(actor, closedCaseId, [pdfId], "v64 seed", "wa-v64-link-closed"),
                CancellationToken.None);
            await linker.ExecuteAsync(
                new(actor, heldCaseId, [pdfId], "v64 seed", "wa-v64-link-held"),
                CancellationToken.None);
            await linker.ExecuteAsync(
                new(actor, triageId, [pdfId, outboundChase1Id, keptInboundId], "v64 seed", "wa-v64-link-triage"),
                CancellationToken.None);
        }

        // Baseline GET shows bulk bar controls, inline bubble actions, exact Chase hint & Case option text.
        using var initialGet = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        initialGet.EnsureSuccessStatusCode();
        var initialRawHtml = await initialGet.Content.ReadAsStringAsync();
        var initialHtml = WebUtility.HtmlDecode(initialRawHtml);
        Assert.Contains("data-wa-bulk-mark=\"NoCaseNeeded\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-bulk-mark=\"PrePegasusCase\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-prepare-file", initialHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-msg-file=\"{pdfId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-chase-open=\"{outboundChase1Id:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-wa-query-open=\"{keptInboundId:D}\"", initialHtml, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.RecordChaseLeaseHint, initialHtml, StringComparison.Ordinal);
        var chaseButton = Regex.Match(
            initialRawHtml,
            $"data-wa-chase-open=\"{outboundChase1Id:D}\"[^>]*data-wa-cases=\"([^\"]+)\"");
        Assert.True(chaseButton.Success);
        using var chaseCases = JsonDocument.Parse(WebUtility.HtmlDecode(chaseButton.Groups[1].Value));
        var chaseCase = Assert.Single(chaseCases.RootElement.EnumerateArray());
        Assert.Equal(inspectionId.ToString("D"), chaseCase.GetProperty("id").GetString());
        Assert.Equal($"{inspectionRef} · Not ready (due work scheduled)", chaseCase.GetProperty("label").GetString());

        async Task CheckChaseRefusalAsync(string expected, string key)
        {
            var formToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var response = await client.PostAsync("/WhatsApp?handler=RecordChase", new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", formToken), new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")), new("messageId", outboundChase2Id.ToString("D")),
                new("targetParty", "QDOS Desk"), new("outcome", "Awaiting estimate"), new("note", "Followed up"),
                new("operationKey", key)
            ]));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains(expected, html, StringComparison.Ordinal);
            Assert.Contains("data-dialog-open-on-load=\"true\"", html, StringComparison.Ordinal);
            Assert.Contains("value=\"Awaiting estimate\"", html, StringComparison.Ordinal);
            Assert.Contains("value=\"Followed up\"", html, StringComparison.Ordinal);
        }

        // The same linked outbound message is not offered a chase when due work is stopped or absent.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.CaseDueWork.Where(d => d.CaseId == inspectionId)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.State, nameof(CaseDueWorkState.Stopped)));
        }
        using (var stopped = await client.GetAsync($"/WhatsApp?chatId={chatId:D}"))
        {
            Assert.DoesNotContain($"data-wa-chase-open=\"{outboundChase1Id:D}\"", await stopped.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        await CheckChaseRefusalAsync(RecordManualCaseChase.NotScheduledRefusal, "wa-v64-stopped-chase");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.CaseDueWork.Where(d => d.CaseId == inspectionId).ExecuteDeleteAsync();
        }
        using (var missing = await client.GetAsync($"/WhatsApp?chatId={chatId:D}"))
        {
            Assert.DoesNotContain($"data-wa-chase-open=\"{outboundChase1Id:D}\"", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        await CheckChaseRefusalAsync(RecordManualCaseChase.NoDueWorkRefusal, "wa-v64-missing-chase");
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            context.CaseDueWork.Add(new CaseDueWorkEntity
            {
                CaseId = inspectionId, MissingMaterialReason = "Waiting for estimate", State = nameof(CaseDueWorkState.Scheduled),
                NextChaseAtUtc = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddDays(1)
            });
            await context.SaveChangesAsync();
        }

        // A posted selection cannot name messages from a different chat.
        var wrongChatToken = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using (var wrongChat = await client.PostAsync("/WhatsApp?handler=MarkMessages", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", wrongChatToken), new("ChatId", Guid.NewGuid().ToString("D")),
            new("decision", WhatsAppTriageDecision.NoCaseNeeded.ToString()), new("messageIds", chatter1Id.ToString("D")),
            new("operationKey", "wa-v64-wrong-chat")
        ])))
        {
            Assert.Equal(HttpStatusCode.Redirect, wrongChat.StatusCode);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            Assert.Equal("Undecided", (await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(m => m.Id == chatter1Id)).TriageDisposition);
        }

        // 1. Mark no Case: mixed selection (2 undecided + 1 linked) -> partial warning + triage pills; idempotent retry; Pre-Pegasus.
        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var markPartialRes = await client.PostAsync(
            "/WhatsApp?handler=MarkMessages",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("decision", WhatsAppTriageDecision.NoCaseNeeded.ToString()),
                new("messageIds", chatter1Id.ToString("D")),
                new("messageIds", chatter2Id.ToString("D")),
                new("messageIds", keptInboundId.ToString("D")),
                new("operationKey", "wa-v64-mark-partial")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, markPartialRes.StatusCode);
        using var afterMarkPartial = await client.GetAsync(markPartialRes.Headers.Location!);
        var afterMarkHtml = WebUtility.HtmlDecode(await afterMarkPartial.Content.ReadAsStringAsync());
        Assert.Contains("Marked 2 messages as No Case needed. Left unchanged: 1 stands linked to a Case.", afterMarkHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-triage-pill=\"NoCaseNeeded\"", afterMarkHtml, StringComparison.Ordinal);

        token = ExtractAntiforgery(afterMarkHtml);
        using var markRetryRes = await client.PostAsync(
            "/WhatsApp?handler=MarkMessages",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("decision", WhatsAppTriageDecision.NoCaseNeeded.ToString()),
                new("messageIds", chatter1Id.ToString("D")),
                new("operationKey", "wa-v64-mark-retry")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, markRetryRes.StatusCode);
        using var afterMarkRetry = await client.GetAsync(markRetryRes.Headers.Location!);
        var afterMarkRetryHtml = WebUtility.HtmlDecode(await afterMarkRetry.Content.ReadAsStringAsync());
        Assert.Contains("Already marked as No Case needed; nothing changed.", afterMarkRetryHtml, StringComparison.Ordinal);

        token = ExtractAntiforgery(afterMarkRetryHtml);
        using var markPreRes = await client.PostAsync(
            "/WhatsApp?handler=MarkMessages",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("decision", WhatsAppTriageDecision.PrePegasusCase.ToString()),
                new("messageIds", prePegasusId.ToString("D")),
                new("operationKey", "wa-v64-mark-pre")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, markPreRes.StatusCode);
        using var afterMarkPre = await client.GetAsync(markPreRes.Headers.Location!);
        var afterMarkPreHtml = WebUtility.HtmlDecode(await afterMarkPre.Content.ReadAsStringAsync());
        Assert.Contains("Marked 1 message as Pre-Pegasus.", afterMarkPreHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-triage-pill=\"PrePegasusCase\"", afterMarkPreHtml, StringComparison.Ordinal);

        // 2. File to Case: bulk linked JPEG + PDF + uncached -> partial warning, brief lease released; unlinked refused & never linked; closed/Held/Triage refused.
        token = ExtractAntiforgery(afterMarkPreHtml);
        using var fileBulkRes = await client.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", keptInboundId.ToString("D")),
                new("messageIds", pdfId.ToString("D")),
                new("messageIds", uncachedId.ToString("D")),
                new("operationKey", "wa-v64-file-bulk")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, fileBulkRes.StatusCode);
        using var afterFileBulk = await client.GetAsync(fileBulkRes.Headers.Location!);
        var afterFileBulkHtml = WebUtility.HtmlDecode(await afterFileBulk.Content.ReadAsStringAsync());
        Assert.Contains(
            $"1 file filed to Images, 1 file filed to Documents on {inspectionRef}. 1 file was not filed: waiting.jpg (Not on office PC).",
            afterFileBulkHtml,
            StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var frame = await scope.ServiceProvider.GetRequiredService<IGetCasePageFrame>()
                .ExecuteAsync(new(inspectionId, actor), CancellationToken.None);
            Assert.Null(frame!.ActiveEditLease);
        }

        // Unlinked message posted to FileToCase is refused and NEVER silently linked.
        token = ExtractAntiforgery(afterFileBulkHtml);
        using var fileUnlinkedRes = await client.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", unlinkedImageId.ToString("D")),
                new("operationKey", "wa-v64-file-unlinked")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, fileUnlinkedRes.StatusCode);
        using var afterFileUnlinked = await client.GetAsync(fileUnlinkedRes.Headers.Location!);
        var afterFileUnlinkedHtml = WebUtility.HtmlDecode(await afterFileUnlinked.Content.ReadAsStringAsync());
        Assert.Contains("The message is not linked to this Case.", afterFileUnlinkedHtml, StringComparison.Ordinal);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var link = await scope.ServiceProvider.GetRequiredService<IWhatsAppCaseActionLinks>()
                .ReadAsync(inspectionId, unlinkedImageId, CancellationToken.None);
            Assert.Null(link);
        }

        // Closed, Held, and Triage Cases refuse File to Case.
        foreach (var refusedCaseId in new[] { closedCaseId, heldCaseId, triageId })
        {
            token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var refusedRes = await client.PostAsync(
                "/WhatsApp?handler=FileToCase",
                new FormUrlEncodedContent(
                [
                    new("__RequestVerificationToken", token),
                    new("ChatId", chatId.ToString("D")),
                    new("caseId", refusedCaseId.ToString("D")),
                    new("messageIds", pdfId.ToString("D")),
                    new("operationKey", $"wa-v64-file-refused-{refusedCaseId:N}")
                ]));
            Assert.Equal(HttpStatusCode.Redirect, refusedRes.StatusCode);
            using var afterRefused = await client.GetAsync(refusedRes.Headers.Location!);
            var refusedHtml = WebUtility.HtmlDecode(await afterRefused.Content.ReadAsStringAsync());
            Assert.Contains(OperatorLabels.WhatsApp.CaseCannotTakeFilesFromWhatsApp, refusedHtml, StringComparison.Ordinal);
        }

        // 3. Colleague lease conflict on File to Case & Record chase names colleague and offers Retry.
        string colleagueLeaseToken;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var colleagueActor = ActionActor.Staff(colleagueId, [StaffRole.Administrator]);
            var wf = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None);
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(inspectionId, wf!.Version, colleagueActor, "wa-v64-colleague-lease"),
                CancellationToken.None);
            colleagueLeaseToken = lease.Token;
        }

        token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var fileConflictRes = await client.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", engImageId.ToString("D")),
                new("operationKey", "wa-v64-file-conflict")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, fileConflictRes.StatusCode);
        using var afterFileConflict = await client.GetAsync(fileConflictRes.Headers.Location!);
        var afterFileConflictHtml = WebUtility.HtmlDecode(await afterFileConflict.Content.ReadAsStringAsync());
        Assert.Contains($"{inspectionRef} is currently being edited by s.patel. Try again once they finish.", afterFileConflictHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-retry-file", afterFileConflictHtml, StringComparison.Ordinal);

        token = ExtractAntiforgery(afterFileConflictHtml);
        using var chaseConflictRes = await client.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", outboundChase1Id.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Awaiting estimate"),
                new("operationKey", "wa-v64-chase-conflict")
            ]));
        Assert.Equal(HttpStatusCode.OK, chaseConflictRes.StatusCode);
        var afterChaseConflictHtml = WebUtility.HtmlDecode(await chaseConflictRes.Content.ReadAsStringAsync());
        Assert.Contains($"{inspectionRef} is currently being edited by s.patel. Try again once they finish.", afterChaseConflictHtml, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open-on-load=\"true\"", afterChaseConflictHtml, StringComparison.Ordinal);
        Assert.Contains("value=\"Awaiting estimate\"", afterChaseConflictHtml, StringComparison.Ordinal);

        // Release colleague lease: Record chase succeeds and releases its brief lease; duplicate refuses.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var colleagueActor = ActionActor.Staff(colleagueId, [StaffRole.Administrator]);
            await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ReleaseAsync(
                new(inspectionId, colleagueActor, "wa-v64-colleague-release", colleagueLeaseToken),
                CancellationToken.None);
        }

        token = ExtractAntiforgery(afterChaseConflictHtml);
        using var chaseOkRes = await client.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", outboundChase1Id.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Estimate promised today"),
                new("note", "Followed up on WhatsApp"),
                new("operationKey", "wa-v64-chase-ok")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, chaseOkRes.StatusCode);
        using var afterChaseOk = await client.GetAsync(chaseOkRes.Headers.Location!);
        var afterChaseOkHtml = WebUtility.HtmlDecode(await afterChaseOk.Content.ReadAsStringAsync());
        Assert.Contains($"Chase recorded on {inspectionRef}.", afterChaseOkHtml, StringComparison.Ordinal);
        Assert.Contains("Chase recorded", afterChaseOkHtml, StringComparison.Ordinal);

        token = ExtractAntiforgery(afterChaseOkHtml);
        using var chaseDupRes = await client.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", outboundChase1Id.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Duplicate"),
                new("operationKey", "wa-v64-chase-dup")
            ]));
        Assert.Equal(HttpStatusCode.OK, chaseDupRes.StatusCode);
        var afterChaseDupHtml = WebUtility.HtmlDecode(await chaseDupRes.Content.ReadAsStringAsync());
        Assert.Contains("That action has already been recorded for this message.", afterChaseDupHtml, StringComparison.Ordinal);

        // 4. Open query refused while NotReady (exact H sentence), and Chase refused on Triage (exact H sentence).
        token = ExtractAntiforgery(afterChaseDupHtml);
        using var queryNotReadyRes = await client.PostAsync(
            "/WhatsApp?handler=OpenQuery",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", keptInboundId.ToString("D")),
                new("queryCategory", "ClientQuery:Pav"),
                new("details", "Early query"),
                new("operationKey", "wa-v64-query-notready")
            ]));
        Assert.Equal(HttpStatusCode.OK, queryNotReadyRes.StatusCode);
        var afterQueryNotReadyHtml = WebUtility.HtmlDecode(await queryNotReadyRes.Content.ReadAsStringAsync());
        Assert.Contains(Pegasus.Core.Lifecycle.CaseQueryRules.ReportNotSentRefusal, afterQueryNotReadyHtml, StringComparison.Ordinal);
        Assert.Contains("data-dialog-open-on-load=\"true\"", afterQueryNotReadyHtml, StringComparison.Ordinal);
        Assert.Contains("value=\"Early query\"", afterQueryNotReadyHtml, StringComparison.Ordinal);

        token = ExtractAntiforgery(afterQueryNotReadyHtml);
        using var chaseTriageRes = await client.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", triageId.ToString("D")),
                new("messageId", outboundChase1Id.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Triage chase"),
                new("operationKey", "wa-v64-chase-triage")
            ]));
        Assert.Equal(HttpStatusCode.OK, chaseTriageRes.StatusCode);
        var afterChaseTriageHtml = WebUtility.HtmlDecode(await chaseTriageRes.Content.ReadAsStringAsync());
        Assert.Contains(OperatorLabels.ActionNotApplied, afterChaseTriageHtml, StringComparison.Ordinal);

        // 5. Engineer (PerformCasework) can File, Record chase, Mark, and Open query; Manage is theirs, without File collection.
        using var engFactory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:default:Token", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
                services.PostConfigure<PolicySchemeOptions>(
                    "Pegasus",
                    options => options.ForwardDefaultSelector = static _ =>
                        IdentityConstants.ApplicationScheme));
        });
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-v64-engineer", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.Engineer.ToString())).Succeeded);
        }

        using var engClient = await SignInAsync(engFactory, "wa-v64-engineer", "Password-1");
        using var engGet = await engClient.GetAsync($"/WhatsApp?chatId={chatId:D}");
        engGet.EnsureSuccessStatusCode();
        var engRawHtml = await engGet.Content.ReadAsStringAsync();
        Assert.Contains("data-wa-bulk-mark=\"NoCaseNeeded\"", engRawHtml, StringComparison.Ordinal);
        Assert.Contains($"data-wa-msg-file=\"{engImageId:D}\"", engRawHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-manage-menu", engRawHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-file-collection-form", engRawHtml, StringComparison.Ordinal);

        // A User has the same casework controls and the same Manage menu, still without File collection.
        await using (var scope = engFactory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var user = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "wa-v64-user", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(user, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, StaffRole.User.ToString())).Succeeded);
        }
        using (var userClient = await SignInAsync(engFactory, "wa-v64-user", "Password-1"))
        using (var userGet = await userClient.GetAsync($"/WhatsApp?chatId={chatId:D}"))
        {
            var html = await userGet.Content.ReadAsStringAsync();
            Assert.Contains("data-wa-bulk-mark=\"NoCaseNeeded\"", html, StringComparison.Ordinal);
            Assert.Contains($"data-wa-msg-file=\"{engImageId:D}\"", html, StringComparison.Ordinal);
            Assert.Contains($"data-wa-chase-open=\"{outboundChase2Id:D}\"", html, StringComparison.Ordinal);
            Assert.Contains("data-wa-manage-menu", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-wa-file-collection-form", html, StringComparison.Ordinal);
        }

        var engToken = ExtractAntiforgery(engRawHtml);
        using var engFileRes = await engClient.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", engToken),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", engImageId.ToString("D")),
                new("operationKey", "wa-v64-eng-file")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engFileRes.StatusCode);
        using var afterEngFile = await engClient.GetAsync(engFileRes.Headers.Location!);
        var afterEngFileHtml = WebUtility.HtmlDecode(await afterEngFile.Content.ReadAsStringAsync());
        Assert.Contains($"1 file filed to Images on {inspectionRef}.", afterEngFileHtml, StringComparison.Ordinal);

        engToken = ExtractAntiforgery(afterEngFileHtml);
        using var engChaseRes = await engClient.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", engToken),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", engOutboundChaseId.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Engineer chased"),
                new("operationKey", "wa-v64-eng-chase")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engChaseRes.StatusCode);
        using var afterEngChase = await engClient.GetAsync(engChaseRes.Headers.Location!);
        var afterEngChaseHtml = WebUtility.HtmlDecode(await afterEngChase.Content.ReadAsStringAsync());
        Assert.Contains($"Chase recorded on {inspectionRef}.", afterEngChaseHtml, StringComparison.Ordinal);

        // Move Case to ReportSent: Chase refuses with exact H sentence; Open query succeeds (even while a colleague holds the edit lease).
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = {CaseLifecycleState.ReportSent.ToString()} WHERE CaseId = {inspectionId}");

        }

        using (var reportSent = await engClient.GetAsync($"/WhatsApp?chatId={chatId:D}"))
        {
            var html = await reportSent.Content.ReadAsStringAsync();
            Assert.Contains($"data-wa-query-open=\"{engInboundQueryId:D}\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain($"data-wa-chase-open=\"{outboundChase2Id:D}\"", html, StringComparison.Ordinal);
        }

        token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var chaseReportSentRes = await client.PostAsync(
            "/WhatsApp?handler=RecordChase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", outboundChase2Id.ToString("D")),
                new("targetParty", "QDOS Desk"),
                new("outcome", "Late chase"),
                new("operationKey", "wa-v64-chase-reportsent")
            ]));
        Assert.Equal(HttpStatusCode.OK, chaseReportSentRes.StatusCode);
        var afterChaseReportSentHtml = WebUtility.HtmlDecode(await chaseReportSentRes.Content.ReadAsStringAsync());
        Assert.Contains(Pegasus.Core.Tasks.RecordManualCaseChase.NotReadyRefusal, afterChaseReportSentHtml, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var colleagueActor = ActionActor.Staff(colleagueId, [StaffRole.Administrator]);
            var wf = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(inspectionId, wf!.Version, colleagueActor, "wa-v64-query-held-lease"),
                CancellationToken.None);
        }

        engToken = ExtractAntiforgery(afterEngChaseHtml);
        using var engQueryRes = await engClient.PostAsync(
            "/WhatsApp?handler=OpenQuery",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", engToken),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", engInboundQueryId.ToString("D")),
                new("queryCategory", "TpiQuery:Salvage"),
                new("details", "Yard queried figure"),
                new("operationKey", "wa-v64-eng-query")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, engQueryRes.StatusCode);
        using var afterEngQuery = await engClient.GetAsync(engQueryRes.Headers.Location!);
        var afterEngQueryHtml = WebUtility.HtmlDecode(await afterEngQuery.Content.ReadAsStringAsync());
        Assert.Contains($"Query opened on {inspectionRef}.", afterEngQueryHtml, StringComparison.Ordinal);
        Assert.Contains("Query", afterEngQueryHtml, StringComparison.Ordinal);

        engToken = ExtractAntiforgery(afterEngQueryHtml);
        using var engQueryDupRes = await engClient.PostAsync(
            "/WhatsApp?handler=OpenQuery",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", engToken),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageId", engInboundQueryId.ToString("D")),
                new("queryCategory", "TpiQuery:Salvage"),
                new("details", "Duplicate query"),
                new("operationKey", "wa-v64-eng-query-dup")
            ]));
        Assert.Equal(HttpStatusCode.OK, engQueryDupRes.StatusCode);
        var afterEngQueryDupHtml = WebUtility.HtmlDecode(await engQueryDupRes.Content.ReadAsStringAsync());
        Assert.Contains("That action has already been recorded for this message.", afterEngQueryDupHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatsAppBulkFileMidBatchLeaseConflictPreservesFirstFileAndRetryFilesRemainderOnly()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        var interceptor = new MidBatchLeaseConflictState();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WhatsApp:Readers:default:Token", "test-whatsapp-pages-token");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ILeaseCaseForEdit>();
                services.AddScoped<ILeaseCaseForEdit>(sp =>
                    new MidBatchLeaseConflictDecorator(sp.GetRequiredService<EfCaseWorkflowStore>(), interceptor));
            });
        });
        using var client = IntakeWebDriver.CreateClient(factory);
        var (inspectionId, _, firstImgId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondPdfId = await SeedReadyPdfAsync(factory.Services, "wa-v64-midbatch-pdf");

        Guid chatId;
        string inspectionRef;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<PegasusIdentityUser>>();
            var colleague = new PegasusIdentityUser { Id = Guid.NewGuid(), UserName = "s.patel", IsEnabled = true, MustChangePassword = false };
            Assert.True((await users.CreateAsync(colleague, "Password-1")).Succeeded);
            Assert.True((await users.AddToRoleAsync(colleague, StaffRole.Administrator.ToString())).Succeeded);
            interceptor.ColleagueActor = ActionActor.Staff(colleague.Id, [StaffRole.Administrator]);

            await scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
                new(actor, inspectionId, [firstImgId, secondPdfId], "midbatch seed", "wa-v64-midbatch-link"),
                CancellationToken.None);

            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<WhatsAppChatEntity>()
                .Where(c => c.ChatJid == BusinessChatJid)
                .Select(c => c.Id)
                .SingleAsync();
            inspectionRef = (await scope.ServiceProvider.GetRequiredService<ICaseWorkflowQueries>()
                .GetAsync(inspectionId, CancellationToken.None))!.Identity.Reference;
        }

        interceptor.ArmConflictOnClaimNumber = 2;

        var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var postRes = await client.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", token),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", firstImgId.ToString("D")),
                new("messageIds", secondPdfId.ToString("D")),
                new("operationKey", "wa-v64-midbatch-run")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, postRes.StatusCode);

        using var afterStop = await client.GetAsync(postRes.Headers.Location!);
        afterStop.EnsureSuccessStatusCode();
        var stopHtml = WebUtility.HtmlDecode(await afterStop.Content.ReadAsStringAsync());
        Assert.Contains($"Filed 1 of 2 files to {inspectionRef} before the edit session ended", stopHtml, StringComparison.Ordinal);
        Assert.Contains("s.patel", stopHtml, StringComparison.Ordinal);
        Assert.Contains("Retry files only the remaining file.", stopHtml, StringComparison.Ordinal);
        Assert.Contains("data-wa-retry-file", stopHtml, StringComparison.Ordinal);
        Assert.Contains($"name=\"messageIds\" value=\"{secondPdfId:D}\"", stopHtml, StringComparison.Ordinal);

        // Release colleague lease, then post Retry with the remaining message id: succeeds cleanly with no duplicate.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<EfCaseWorkflowStore>().ReleaseAsync(
                new(inspectionId, interceptor.ColleagueActor!, "wa-v64-midbatch-release", interceptor.ColleagueLeaseToken!),
                CancellationToken.None);
        }

        var retryToken = ExtractAntiforgery(stopHtml);
        using var retryRes = await client.PostAsync(
            "/WhatsApp?handler=FileToCase",
            new FormUrlEncodedContent(
            [
                new("__RequestVerificationToken", retryToken),
                new("ChatId", chatId.ToString("D")),
                new("caseId", inspectionId.ToString("D")),
                new("messageIds", secondPdfId.ToString("D")),
                new("operationKey", "wa-v64-midbatch-retry")
            ]));
        Assert.Equal(HttpStatusCode.Redirect, retryRes.StatusCode);

        using var afterRetry = await client.GetAsync(retryRes.Headers.Location!);
        var retryHtml = WebUtility.HtmlDecode(await afterRetry.Content.ReadAsStringAsync());
        Assert.Contains($"1 file filed to Documents on {inspectionRef}.", retryHtml, StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var links = scope.ServiceProvider.GetRequiredService<IWhatsAppCaseActionLinks>();
            var firstLink = await links.ReadAsync(inspectionId, firstImgId, CancellationToken.None);
            var secondLink = await links.ReadAsync(inspectionId, secondPdfId, CancellationToken.None);
            Assert.NotNull(firstLink?.PromotedCaseDocumentId);
            Assert.NotNull(secondLink?.PromotedCaseDocumentId);
            Assert.NotEqual(firstLink!.PromotedCaseDocumentId, secondLink!.PromotedCaseDocumentId);
        }
    }

    private sealed class MidBatchLeaseConflictState
    {
        public int ClaimCalls;
        public int ArmConflictOnClaimNumber;
        public ActionActor? ColleagueActor;
        public string? ColleagueLeaseToken;
    }

    private sealed class MidBatchLeaseConflictDecorator(
        ILeaseCaseForEdit inner,
        MidBatchLeaseConflictState state) : ILeaseCaseForEdit
    {
        public async Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref state.ClaimCalls);
            if (state.ArmConflictOnClaimNumber > 0
                && call == state.ArmConflictOnClaimNumber
                && state.ColleagueActor is { } colleague)
            {
                var held = await inner.ClaimAsync(
                    new ClaimCaseEditLeaseRequest(request.CaseId, request.ExpectedVersion, colleague, "wa-v64-midbatch-hijack"),
                    cancellationToken);
                state.ColleagueLeaseToken = held.Token;
            }

            return await inner.ClaimAsync(request, cancellationToken);
        }

        public Task<CaseEditLease> HeartbeatAsync(HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            inner.HeartbeatAsync(request, cancellationToken);

        public Task<CaseEditLease?> ResumeAsync(ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            inner.ResumeAsync(request, cancellationToken);

        public Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            inner.ReleaseAsync(request, cancellationToken);

        public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            inner.RaiseRequestAsync(request, cancellationToken);

        public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
            inner.AnswerRequestAsync(request, cancellationToken);

        public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
            inner.ReadRequestAsync(caseId, actor, cancellationToken);
    }

    private static async Task SeedChatsAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        await store.ApplyBatchAsync("default",
            new(
                Guid.NewGuid(),
                false,
                At,
                new WhatsAppHealthInput("OFFICE-PC", true, 2, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(BusinessChatJid, "Oakwood Repairs", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(PrivateChatJid, "Family Chat", false, null, null, null, null, null, false, At.AddMinutes(1), 0, 0, null, false, false)
                ],
                null,
                null,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var privateChat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == PrivateChatJid);
        privateChat.AuditSeedCategory = WhatsAppAuditCategories.Private;
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ForgedRevokedLinkAndMarkPostsUseTheExistingRefusalOnBothPages()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (caseId, _, _, revokedId, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var linkableId = await SeedTextMessageAsync(factory.Services, "wa-v64-mixed-link");
        var markableId = await SeedTextMessageAsync(factory.Services, "wa-v64-mixed-mark");
        Guid chatId;
        string caseReference;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<RetainedWhatsAppMessageEntity>().Where(m => m.Id == revokedId).Select(m => m.ChatId).SingleAsync();
            caseReference = await context.Cases.Where(c => c.Id == caseId).Select(c => c.Reference).SingleAsync();
        }
        async Task RefusedAsync(string url, params KeyValuePair<string, string>[] fields)
        {
            var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var response = await client.PostAsync(url, new FormUrlEncodedContent(
                fields.Prepend(new KeyValuePair<string, string>("__RequestVerificationToken", token))));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            using var page = await client.GetAsync(response.Headers.Location!);
            Assert.Contains(OperatorLabels.ActionNotApplied, WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        }
        await RefusedAsync("/WhatsApp?handler=LinkMessages", new("ChatId", chatId.ToString("D")), new("caseReference", caseReference),
            new("messageIds", revokedId.ToString("D")), new("operationKey", "wa-v64-revoked-viewer-link"));
        await RefusedAsync("/WhatsApp?handler=MarkMessages", new("ChatId", chatId.ToString("D")), new("decision", "NoCaseNeeded"),
            new("messageIds", revokedId.ToString("D")), new("operationKey", "wa-v64-revoked-viewer-mark"));
        await RefusedAsync($"/Cases/{caseId:D}?handler=LinkWhatsApp", new("messageIds", revokedId.ToString("D")),
            new("operationKey", "wa-v64-revoked-case-link"));
        async Task MixedAsync(string url, string expected, params KeyValuePair<string, string>[] fields)
        {
            var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var response = await client.PostAsync(url, new FormUrlEncodedContent(
                fields.Prepend(new KeyValuePair<string, string>("__RequestVerificationToken", token))));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            using var page = await client.GetAsync(response.Headers.Location!);
            Assert.Contains(expected, WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()), StringComparison.Ordinal);
        }
        await MixedAsync("/WhatsApp?handler=LinkMessages", $"Linked to {caseReference}. Left unchanged: 1 message deleted.",
            new("ChatId", chatId.ToString("D")), new("caseReference", caseReference),
            new("messageIds", revokedId.ToString("D")), new("messageIds", linkableId.ToString("D")), new("operationKey", "wa-v64-mixed-link"));
        await MixedAsync("/WhatsApp?handler=MarkMessages", "Marked 1 message as No Case needed. Left unchanged: 1 message deleted.",
            new("ChatId", chatId.ToString("D")), new("decision", "NoCaseNeeded"),
            new("messageIds", revokedId.ToString("D")), new("messageIds", markableId.ToString("D")), new("operationKey", "wa-v64-mixed-mark"));
        await using var verify = factory.Services.CreateAsyncScope();
        var verificationFactory = verify.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var verificationContext = await verificationFactory.CreateDbContextAsync();
        Assert.False(await verificationContext.Set<WhatsAppMessageCaseLinkEntity>().AnyAsync(l => l.MessageId == revokedId && l.UnlinkedAtUtc == null));
        Assert.Equal("Undecided", (await verificationContext.Set<RetainedWhatsAppMessageEntity>().SingleAsync(m => m.Id == revokedId)).TriageDisposition);
    }

    [Fact]
    public async Task SendToImageIntakeClaimsTheChosenPicturesOnceAndReportsWhatItLeftUnchanged()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);
        var (_, _, _, revokedId, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var textId = await SeedTextMessageAsync(factory.Services, "wa-send-text");
        var pictureId = await SeedMissingStagedBlobAsync(factory.Services, "wa-send-picture");
        Guid chatId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<RetainedWhatsAppMessageEntity>().Where(m => m.Id == revokedId).Select(m => m.ChatId).SingleAsync();
        }

        async Task<string> SendAsync(Guid forChat, params Guid[] ids)
        {
            var token = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
            using var response = await client.PostAsync("/WhatsApp?handler=SendToImageIntake", new FormUrlEncodedContent(
                ids.Select(id => new KeyValuePair<string, string>("messageIds", id.ToString("D")))
                    .Prepend(new("operationKey", "wa-send-" + Guid.NewGuid().ToString("N")))
                    .Prepend(new("ChatId", forChat.ToString("D")))
                    .Prepend(new("__RequestVerificationToken", token))));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            using var page = await client.GetAsync(response.Headers.Location!);
            return WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
        }

        async Task<int> ClaimsAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            return await context.Set<WhatsAppBurstClaimEntity>().CountAsync();
        }

        // A post without the antiforgery token is refused and claims nothing.
        using (var forged = await client.PostAsync("/WhatsApp?handler=SendToImageIntake", new FormUrlEncodedContent(
            [new("ChatId", chatId.ToString("D")), new("messageIds", pictureId.ToString("D"))])))
        {
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        }

        Assert.Equal(0, await ClaimsAsync());

        // A selection naming a message of another chat is refused whole.
        Assert.Contains(OperatorLabels.ActionNotApplied, await SendAsync(Guid.NewGuid(), pictureId), StringComparison.Ordinal);
        Assert.Equal(0, await ClaimsAsync());

        var mixed = await SendAsync(chatId, pictureId, textId, revokedId);
        Assert.Contains(
            "Sent 1 picture to Vehicle images. Left unchanged: 1 not a JPEG or PNG picture, 1 message deleted.",
            mixed,
            StringComparison.Ordinal);
        Assert.Equal(1, await ClaimsAsync());

        // A second click on the same picture files nothing twice.
        var again = await SendAsync(chatId, pictureId);
        Assert.Contains("Nothing sent to Vehicle images: 1 already in Vehicle images.", again, StringComparison.Ordinal);
        Assert.Equal(1, await ClaimsAsync());
    }

    [Fact]
    public async Task ConcurrentQueriesAndUnlinkNeverLeaveAnUnrecordedQuery()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = ConfiguredPagesFactory(baseFactory);
        var (caseId, _, firstId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondId = await SeedTextMessageAsync(factory.Services, "wa-v64-query-unlink-race");
        var thirdId = await SeedTextMessageAsync(factory.Services, "wa-v64-query-already-unlinked");
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
                new(actor, caseId, [firstId, secondId, thirdId], "v64 seed", "wa-v64-query-race-link"), CancellationToken.None);
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.CaseWorkflows.Where(w => w.CaseId == caseId)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.State, nameof(CaseLifecycleState.ReportSent)));
        }

        async Task<(Guid? Id, WhatsAppCaseLinkError? Error)> OpenAsync(Guid messageId, string key)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            try
            {
                var id = await scope.ServiceProvider.GetRequiredService<OpenWhatsAppCaseQuery>()
                    .ExecuteAsync(new(actor, caseId, messageId, key, "details", CaseQueryCategoryType.Miscellaneous, null), CancellationToken.None);
                return (id, null);
            }
            catch (WhatsAppCaseLinkException ex)
            {
                return (null, ex.Error);
            }
        }

        var concurrent = await Task.WhenAll(OpenAsync(firstId, "wa-v64-query-race-1"), OpenAsync(firstId, "wa-v64-query-race-2"));
        var winner = Assert.Single(concurrent, result => result.Id is not null);
        Assert.Single(concurrent, result => result.Error == WhatsAppCaseLinkError.AlreadyRecorded);
        var winningKey = concurrent[0].Id is not null ? "wa-v64-query-race-1" : "wa-v64-query-race-2";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var query = new OpenCaseQueryRequest(caseId, actor, winningKey, null, CaseQueryChannel.WhatsApp, "details", CaseQueryCategoryType.Miscellaneous, null) { WhatsAppMessageId = firstId };
            Assert.Equal(winner.Id, await scope.ServiceProvider.GetRequiredService<IOpenCaseQuery>().ExecuteAsync(query, CancellationToken.None));
            Assert.Equal(winner.Id, await scope.ServiceProvider.GetRequiredService<OpenWhatsAppCaseQuery>()
                .ExecuteAsync(new(actor, caseId, firstId, winningKey, "details", CaseQueryCategoryType.Miscellaneous, null), CancellationToken.None));
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            Assert.Equal(1, await context.CaseQueries.CountAsync(q => q.CaseId == caseId));
            var firstAggregate = firstId.ToString("D");
            Assert.Equal(1, await context.ActionHistory.CountAsync(h => h.EventKind == "whatsapp_query_opened" && h.AggregateId == firstAggregate));
            var link = await context.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync(l => l.CaseId == caseId && l.MessageId == firstId);
            Assert.Equal(winner.Id, link.CaseQueryId);
        }

        async Task UnlinkAsync()
        {
            await using var scope = factory.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<UnlinkWhatsAppMessageFromCase>().ExecuteAsync(
                new(actor, caseId, secondId, "wrong Case", "wa-v64-query-race-unlink"), CancellationToken.None);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<UnlinkWhatsAppMessageFromCase>().ExecuteAsync(
                new(actor, caseId, thirdId, "wrong Case", "wa-v64-query-already-unlinked"), CancellationToken.None);
            var query = new OpenCaseQueryRequest(caseId, actor, "wa-v64-query-after-unlink", null, CaseQueryChannel.WhatsApp, "details", CaseQueryCategoryType.Miscellaneous, null) { WhatsAppMessageId = thirdId };
            var refusal = await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => scope.ServiceProvider.GetRequiredService<IOpenCaseQuery>().ExecuteAsync(query, CancellationToken.None));
            Assert.Equal(WhatsAppCaseLinkError.LinkNotFound, refusal.Error);
        }
        var opening = OpenAsync(secondId, "wa-v64-query-unlink-open");
        var unlinking = UnlinkAsync();
        await Task.WhenAll(opening, unlinking);
        var outcome = await opening;
        Assert.True(outcome.Id is not null || outcome.Error == WhatsAppCaseLinkError.LinkNotFound);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            var link = await context.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync(l => l.CaseId == caseId && l.MessageId == secondId);
            Assert.NotNull(link.UnlinkedAtUtc);
            Assert.Equal(outcome.Id, link.CaseQueryId);
            Assert.Equal(outcome.Id is null ? 1 : 2, await context.CaseQueries.CountAsync(q => q.CaseId == caseId));
        }
    }

    [Fact]
    public void StaleAndExpiredLeaseRefusalsUseTheCasePageSentences()
    {
        var caseId = Guid.NewGuid();
        Assert.Equal("Edit mode could not be entered because the case changed. Reload the case and try again.",
            Pegasus.Web.Pages.Cases.CaseMutationPageModel.ClaimLeaseFailureMessage(new CaseVersionConflictException(caseId, 1, 2)));
        Assert.Equal("Edit mode could not be entered because the previous edit attempt expired. Reload the case and try again.",
            Pegasus.Web.Pages.Cases.CaseMutationPageModel.ClaimLeaseFailureMessage(new CaseEditLeaseExpiredException(caseId, 2)));
    }

    [Fact]
    public async Task FilingUsesCurrentVersionAfterGetAndShowsInjectedVersionConflictWithoutRetry()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var configured = ConfiguredPagesFactory(baseFactory);
        var injected = new VersionConflictSwitch();
        using var factory = configured.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ILeaseCaseForEdit>();
            services.AddScoped<ILeaseCaseForEdit>(provider => new InjectedVersionConflictLeases(provider.GetRequiredService<EfCaseWorkflowStore>(), injected));
        }));
        using var client = IntakeWebDriver.CreateClient(factory);
        var (caseId, _, firstId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var secondId = await SeedReadyImageAsync(factory.Services, "wa-v64-version-conflict", "image/png");
        Guid chatId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            await scope.ServiceProvider.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
                new(actor, caseId, [firstId, secondId], "v64 seed", "wa-v64-version-link"), CancellationToken.None);
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            chatId = await context.Set<RetainedWhatsAppMessageEntity>().Where(m => m.Id == firstId).Select(m => m.ChatId).SingleAsync();
        }
        using var get = await client.GetAsync($"/WhatsApp?chatId={chatId:D}");
        get.EnsureSuccessStatusCode();
        var token = ExtractAntiforgery(await get.Content.ReadAsStringAsync());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
            await using var context = await dbFactory.CreateDbContextAsync();
            await context.CaseWorkflows.Where(w => w.CaseId == caseId)
                .ExecuteUpdateAsync(set => set.SetProperty(w => w.Version, w => w.Version + 1));
        }
        using var filed = await client.PostAsync("/WhatsApp?handler=FileToCase", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", token), new("ChatId", chatId.ToString("D")), new("caseId", caseId.ToString("D")),
            new("messageIds", firstId.ToString("D")), new("operationKey", "wa-v64-current-version")
        ]));
        Assert.Equal(HttpStatusCode.Redirect, filed.StatusCode);
        using var afterFiled = await client.GetAsync(filed.Headers.Location!);
        var afterFiledHtml = WebUtility.HtmlDecode(await afterFiled.Content.ReadAsStringAsync());
        Assert.Contains("1 file filed to Images", afterFiledHtml, StringComparison.Ordinal);
        injected.Reject = true;
        token = ExtractAntiforgery(afterFiledHtml);
        using var refused = await client.PostAsync("/WhatsApp?handler=FileToCase", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", token), new("ChatId", chatId.ToString("D")), new("caseId", caseId.ToString("D")),
            new("messageIds", secondId.ToString("D")), new("operationKey", "wa-v64-injected-version")
        ]));
        Assert.Equal(HttpStatusCode.Redirect, refused.StatusCode);
        using var afterRefused = await client.GetAsync(refused.Headers.Location!);
        var refusedHtml = WebUtility.HtmlDecode(await afterRefused.Content.ReadAsStringAsync());
        Assert.Contains("Edit mode could not be entered because the case changed. Reload the case and try again.", refusedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-retry-file", refusedHtml, StringComparison.Ordinal);
        await using var verifyScope = factory.Services.CreateAsyncScope();
        var link = await verifyScope.ServiceProvider.GetRequiredService<IWhatsAppCaseActionLinks>().ReadAsync(caseId, secondId, CancellationToken.None);
        Assert.NotNull(link);
        Assert.Null(link.PromotedCaseDocumentId);
    }

    [Fact]
    public async Task AWhatsAppPictureMergedFromVehicleImagesShowsFiledInImagesOnTheCaseConversation()
    {
        var counter = new SqlStatementCounter();
        using var baseFactory = new IntakeWebApplicationFactory(
            "Development",
            true,
            recognitionEngine: new FakeVrmRecognitionEngine(), commandInterceptor: counter);
        using var factory = ConfiguredPagesFactory(baseFactory);
        using var client = IntakeWebDriver.CreateClient(factory);

        var caseId = await ImageIntakeTestData.SeedInstructionCaseAsync(
            factory, client, "AB12 CDE", "WA-MERGE-BADGE-01");
        await ImageIntakeTestData.ProcessCustodyAsync(baseFactory, ExternalWorkKinds.CreateCaseCustody);

        var pngBytes = Convert.FromBase64String(MultiFormatFixture.TinyPngBase64);
        var pngShaHex = Convert.ToHexString(SHA256.HashData(pngBytes));
        await using var setup = factory.Services.CreateAsyncScope();
        var services = setup.ServiceProvider;
        var (record, members) = await ImageCaseCustodyIntegrationTests.RegisterTwoPhotographsAsync(
            factory, client, services);
        await ImageIntakeTestData.ProcessImageCaseCustodyAsync(baseFactory);
        var (otherCase, _, unfiledMsgId, _, _) = await SeedCaseAndMessagesAsync(factory.Services);
        var mergedMsgId = await SeedReadyImageAsync(factory.Services, "wa-merged-shot", "image/png", pngBytes);
        await using var db = await services.GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        var chatId = await db.Set<RetainedWhatsAppMessageEntity>()
            .Where(message => message.Id == mergedMsgId).Select(message => message.ChatId).SingleAsync();
        var staff = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
        await services.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
            new(staff, caseId, [mergedMsgId, unfiledMsgId], "Linked for merge badge test.", "wa-merge-badge-link"),
            CancellationToken.None);

        // Before the Vehicle images record merges, both kept pictures say Ready to file.
        var beforeHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?handler=WhatsAppTab&mode=linked");
        var beforeMergedCard = MessageCardHtml(beforeHtml, mergedMsgId);
        Assert.Contains("data-media-state=\"ready\"", beforeMergedCard, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.ReadyToFile, beforeMergedCard, StringComparison.Ordinal);

        // A record merge or a failed fold is not evidence of a Case file.
        var mergeId = await ImageCaseCustodyIntegrationTests.LinkAndMergeAsync(
            services, record, members, caseId);
        var work = db.ExternalWorkItems.Where(item => item.Id == mergeId);
        foreach (var state in new[] { "pending", "failed" })
        {
            await work.ExecuteUpdateAsync(set => set.SetProperty(item => item.State, state));
            var waiting = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?handler=WhatsAppTab&mode=linked");
            Assert.Contains(OperatorLabels.WhatsApp.ReadyToFile, MessageCardHtml(waiting, mergedMsgId), StringComparison.Ordinal);
        }
        await work.ExecuteUpdateAsync(set => set.SetProperty(item => item.State, "pending"));
        await services.GetRequiredService<IProcessQueuedCustody>().ExecuteAsync(mergeId, default);

        var (leaseToken, version) = await ClaimLeaseAsync(factory.Services, caseId, "wa-merge-badge-lease");
        using var tabRequest = new HttpRequestMessage(HttpMethod.Get, $"/Cases/{caseId:D}?handler=WhatsAppTab&mode=linked");
        tabRequest.Headers.Add("X-Pegasus-Edit-Lease", leaseToken);
        counter.Reset();
        using var tabResponse = await client.SendAsync(tabRequest);
        tabResponse.EnsureSuccessStatusCode();
        var afterHtml = await tabResponse.Content.ReadAsStringAsync();
        Assert.Equal(1, counter.CountMatching(sql => sql.Contains("[CaseImageFilings]", StringComparison.Ordinal)));

        var mergedCard = MessageCardHtml(afterHtml, mergedMsgId);
        Assert.Contains("data-media-state=\"filed\"", mergedCard, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.FiledInImages, mergedCard, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.WhatsApp.ReadyToFile, mergedCard, StringComparison.Ordinal);
        Assert.DoesNotContain($"data-case-wa-file=\"{mergedMsgId:D}\"", mergedCard, StringComparison.Ordinal);

        var unfiledCard = MessageCardHtml(afterHtml, unfiledMsgId);
        Assert.Contains("data-media-state=\"ready\"", unfiledCard, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.WhatsApp.ReadyToFile, unfiledCard, StringComparison.Ordinal);
        Assert.Contains($"data-case-wa-file=\"{unfiledMsgId:D}\"", unfiledCard, StringComparison.Ordinal);

        // The WhatsApp page and the bulk dialogue use the same per-Case answer.
        var page = await IntakeWebDriver.GetHtmlAsync(client, $"/WhatsApp?chatId={chatId:D}");
        var article = Regex.Match(page, $"<article[^>]*data-wa-message=\"{mergedMsgId:D}\"[^>]*>.*?</article>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant).Value;
        Assert.Contains(OperatorLabels.WhatsApp.FiledInImages, article, StringComparison.Ordinal);
        Assert.DoesNotContain("data-wa-msg-file", article, StringComparison.Ordinal);
        Assert.Contains($"\"filedCases\":[\"{caseId:D}\"]", WebUtility.HtmlDecode(article), StringComparison.Ordinal);

        var single = await services.GetRequiredService<FileWhatsAppMediaToCase>().ExecuteAsync(
            new(staff, caseId, mergedMsgId, WhatsAppFileTarget.Image, "wa-same-file", version, leaseToken), default);
        Assert.Null(single.DocumentOccurrenceId);
        await services.GetRequiredService<ILeaseCaseForEdit>().ReleaseAsync(
            new(caseId, staff, "wa-badge-release", leaseToken), default);
        var count = await db.Set<DocumentOccurrenceEntity>().CountAsync(row => row.CaseId == caseId);
        // A stale dialogue still posts both ids. Only the new picture files.
        using var bulk = await client.PostAsync("/WhatsApp?handler=FileToCase", new FormUrlEncodedContent(
        [
            new("__RequestVerificationToken", ExtractAntiforgery(page)),
            new("ChatId", chatId.ToString("D")),
            new("caseId", caseId.ToString("D")),
            new("messageIds", mergedMsgId.ToString("D")),
            new("messageIds", unfiledMsgId.ToString("D")),
            new("operationKey", "wa-badge-bulk")
        ]));
        Assert.Equal(HttpStatusCode.Redirect, bulk.StatusCode);
        using var afterBulk = await client.GetAsync(bulk.Headers.Location!);
        var bulkHtml = WebUtility.HtmlDecode(await afterBulk.Content.ReadAsStringAsync());
        Assert.Contains("1 file filed to Images", bulkHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Already filed on", bulkHtml, StringComparison.Ordinal);
        Assert.Equal(count + 1, await db.Set<DocumentOccurrenceEntity>().CountAsync(row => row.CaseId == caseId));
        var links = services.GetRequiredService<IWhatsAppCaseActionLinks>();
        Assert.Null((await links.ReadAsync(caseId, mergedMsgId, default))!.PromotedCaseDocumentId);
        Assert.NotNull((await links.ReadAsync(caseId, unfiledMsgId, default))!.PromotedCaseDocumentId);

        await services.GetRequiredService<LinkWhatsAppMessagesToCase>().ExecuteAsync(
            new(staff, otherCase, [mergedMsgId], "Another Case.", "wa-badge-another"), default);
        var other = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{otherCase:D}?handler=WhatsAppTab&mode=linked");
        Assert.Contains(OperatorLabels.WhatsApp.ReadyToFile, MessageCardHtml(other, mergedMsgId), StringComparison.Ordinal);

        var hash = pngShaHex.ToLowerInvariant();
        var versionId = await db.Set<CaseImageFilingEntity>().Where(row =>
            row.CaseId == caseId && row.OwnsHash && row.Sha256 == hash).Select(row => row.VersionId).SingleAsync();
        Assert.NotNull(versionId);
        var copy = db.Set<DocumentVersionEntity>().Where(row => row.Id == versionId);
        await copy.ExecuteUpdateAsync(set => set.SetProperty(row => row.CustodyStatus, DocumentCustodyStatus.Failed));
        var failed = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?handler=WhatsAppTab&mode=linked");
        Assert.Contains(OperatorLabels.WhatsApp.ReadyToFile, MessageCardHtml(failed, mergedMsgId), StringComparison.Ordinal);
        await copy.ExecuteUpdateAsync(set => set.SetProperty(row => row.CustodyStatus, DocumentCustodyStatus.Confirmed)
            .SetProperty(row => row.IsLogicallyRemoved, true).SetProperty(row => row.IsCurrent, false));
        // A pre-migration merge has no decision rows. Neither removal
        // nor the lack of a row should offer staff a second filing.
        await db.Set<CaseImageFilingEntity>().Where(row => row.CaseId == caseId && row.Sha256 == hash)
            .ExecuteDeleteAsync();
        counter.Reset();
        var removed = await IntakeWebDriver.GetHtmlAsync(client, $"/Cases/{caseId:D}?handler=WhatsAppTab&mode=linked");
        Assert.Contains(OperatorLabels.WhatsApp.FiledInImages, MessageCardHtml(removed, mergedMsgId), StringComparison.Ordinal);
        Assert.DoesNotContain("data-case-wa-file=", MessageCardHtml(removed, mergedMsgId), StringComparison.Ordinal);
        Assert.Equal(1, counter.CountMatching(sql => sql.Contains("[CaseImageFilings]", StringComparison.Ordinal)));
        await copy.ExecuteUpdateAsync(set => set.SetProperty(row => row.IsLogicallyRemoved, false)
            .SetProperty(row => row.IsCurrent, true));
        var historical = await IntakeWebDriver.GetHtmlAsync(client, $"/WhatsApp?chatId={chatId:D}");
        var historicalCard = Regex.Match(historical, $"<article[^>]*data-wa-message=\"{mergedMsgId:D}\"[^>]*>.*?</article>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant).Value;
        Assert.Contains(OperatorLabels.WhatsApp.FiledInImages, historicalCard, StringComparison.Ordinal);
        Assert.Contains($"\"filedCases\":[\"{caseId:D}\"]", WebUtility.HtmlDecode(historicalCard), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JumpingToAnOlderMessageRendersAWindowWithNewestMessagesLink()
    {
        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("WhatsApp:Readers:alex:Token", "test-whatsapp-pages-token"));
        using var client = IntakeWebDriver.CreateClient(factory);

        Guid chatId;
        Guid olderMessageId;
        Guid newestMessageId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>().CreateDbContextAsync();
            var chat = new WhatsAppChatEntity
            {
                Id = Guid.NewGuid(),
                ChatJid = "wa-window-jump@g.us",
                DisplayName = "Window Jump Garage",
                IsGroup = true,
                UpdatedAtUtc = At
            };
            context.Add(chat);
            chatId = chat.Id;

            var messages = new List<RetainedWhatsAppMessageEntity>();
            for (var number = 1; number <= 65; number++)
            {
                var message = new RetainedWhatsAppMessageEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = chat.Id,
                    ProviderMessageId = $"wa-window-jump-{number}",
                    FromMe = false,
                    TimestampUtc = At.AddMinutes(number),
                    MessageType = "chat",
                    Body = $"Window message {number}",
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = At,
                    UpdatedAtUtc = At
                };
                messages.Add(message);
                context.Add(message);
            }

            await context.SaveChangesAsync();
            olderMessageId = messages[4].Id;
            newestMessageId = messages[^1].Id;
        }

        var windowHtml = await IntakeWebDriver.GetHtmlAsync(
            client, $"/WhatsApp?chatId={chatId:D}&messageId={olderMessageId:D}");

        Assert.Contains($"data-wa-message=\"{olderMessageId:D}\"", windowHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"data-wa-message=\"{newestMessageId:D}\"", windowHtml, StringComparison.OrdinalIgnoreCase);
        var newestLink = Regex.Match(
            windowHtml,
            $"<a[^>]*>{Regex.Escape(OperatorLabels.WhatsApp.NewestMessages)}</a>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(newestLink.Success, "Expected the Newest messages link when viewing a message window.");
        Assert.Contains($"chatId={chatId:D}", newestLink.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("messageId=", newestLink.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("beforeUtc=", newestLink.Value, StringComparison.OrdinalIgnoreCase);

        var latestHtml = await IntakeWebDriver.GetHtmlAsync(client, $"/WhatsApp?chatId={chatId:D}");
        Assert.Contains($"data-wa-message=\"{newestMessageId:D}\"", latestHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($">{OperatorLabels.WhatsApp.NewestMessages}</a>", latestHtml, StringComparison.Ordinal);
    }

    private static string MessageCardHtml(string html, Guid messageId)
    {
        var match = Regex.Match(
            html,
            $"<article[^>]*data-case-wa-msg=\"{messageId:D}\"[^>]*>.*?</article>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Expected WhatsApp message card for {messageId:D}.");
        return match.Value;
    }

    private sealed class VersionConflictSwitch { public bool Reject { get; set; } }

    private sealed class InjectedVersionConflictLeases(ILeaseCaseForEdit inner, VersionConflictSwitch injected) : ILeaseCaseForEdit
    {
        public Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
            injected.Reject ? throw new CaseVersionConflictException(request.CaseId, request.ExpectedVersion, request.ExpectedVersion + 1) : inner.ClaimAsync(request, cancellationToken);
        public Task<CaseEditLease> HeartbeatAsync(HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) => inner.HeartbeatAsync(request, cancellationToken);
        public Task<CaseEditLease?> ResumeAsync(ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) => inner.ResumeAsync(request, cancellationToken);
        public Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken) => inner.ReleaseAsync(request, cancellationToken);
        public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) => inner.RaiseRequestAsync(request, cancellationToken);
        public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) => inner.AnswerRequestAsync(request, cancellationToken);
        public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) => inner.ReadRequestAsync(caseId, actor, cancellationToken);
    }

    private static async Task<(Guid InspectionId, Guid TriageId, Guid KeptMessageId, Guid RevokedMessageId, byte[] JpegBytes)>
        SeedCaseAndMessagesAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var createCase = scope.ServiceProvider.GetRequiredService<ICreateManualCase>();
        var actor = ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);

        var inspection = await createCase.ExecuteAsync(
            new(actor, "wa-web-inspection-1", "QDOS", CaseType.Inspection,
                new(ClaimantName: "Jane Doe", ClaimNumber: "WA-1", VehicleRegistration: "XY12ZZZ")),
            CancellationToken.None);
        var triage = await createCase.ExecuteAsync(
            new(actor, "wa-web-triage-1", "QDOS", CaseType.Triage,
                new(VehicleRegistration: "AB12CDE")),
            CancellationToken.None);

        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        var staging = scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>();
        var hashKept = new string('A', 64);
        var hashRevoked = new string('B', 64);
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };

        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(1);
        await store.ApplyBatchAsync("default",
            new(
                Guid.NewGuid(),
                false,
                now,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 0, 0, 0, 0, null, false, now, 1),
                null,
                [
                    new WhatsAppChatInput(BusinessChatJid, "QDOS Desk", false, null, null, null, null, null, false, now, 0, 0, null, false, false)
                ],
                null,
                [
                    EmptyMessage("wa-msg-kept", BusinessChatJid, now) with
                    {
                        MessageType = "image",
                        Caption = "Front bumper damage on XY12 ZZZ",
                        FileName = "bumper.jpg",
                        MimeType = "image/jpeg",
                        FileSize = jpegBytes.Length,
                        FileHash = hashKept,
                        IsMediaLocallyCached = true,
                        InlineThumbnailBase64 = Convert.ToBase64String(jpegBytes),
                        FreshRegistrations = ["XY12 ZZZ"]
                    },
                    EmptyMessage("wa-msg-revoked", BusinessChatJid, now.AddMinutes(1)) with
                    {
                        MessageType = "image",
                        Caption = "Secret revoked caption",
                        FileName = "deleted.jpg",
                        MimeType = "image/jpeg",
                        FileSize = jpegBytes.Length,
                        FileHash = hashRevoked,
                        IsMediaLocallyCached = true,
                        RevokedAtUtc = now.AddMinutes(2)
                    }
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            now,
            CancellationToken.None);

        var keptKey = await staging.StoreAsync(hashKept, jpegBytes, "image/jpeg", CancellationToken.None);
        var revokedKey = await staging.StoreAsync(hashRevoked, jpegBytes, "image/jpeg", CancellationToken.None);
        await store.RecordStagedMediaAsync("default", "wa-msg-kept", keptKey, hashKept, 1, now, CancellationToken.None);
        await store.RecordStagedMediaAsync("default", "wa-msg-revoked", revokedKey, hashRevoked, 1, now, CancellationToken.None);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var chat = await context.Set<WhatsAppChatEntity>().SingleAsync(c => c.ChatJid == BusinessChatJid);
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chat.Id,
            OrganizationId = principal.OrganizationId,
            State = WhatsAppLinkStates.Confirmed,
            EvidenceKind = WhatsAppLinkEvidence.Staff,
            CreatedAtUtc = now,
            OperationKey = "wa-web-confirm-principal",
            Version = 1
        });
        await context.SaveChangesAsync();

        var keptId = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(m => m.ProviderMessageId == "wa-msg-kept")
            .Select(m => m.Id)
            .SingleAsync();
        var revokedId = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(m => m.ProviderMessageId == "wa-msg-revoked")
            .Select(m => m.Id)
            .SingleAsync();

        return (inspection.CaseId, triage.CaseId, keptId, revokedId, jpegBytes);
    }

    private static WhatsAppMessageInput EmptyMessage(string id, string chatJid, DateTimeOffset at) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, null, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);
}
