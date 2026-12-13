using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Workflow;

namespace Pegasus.IntegrationTests;

public sealed partial class WorkflowConfigurationWebTests
{
    /// <summary>
    /// A deployment with no WhatsApp bearer token shows no WhatsApp panel and
    /// its handler answers 404; one with the token shows how many days
    /// messages not linked to a Case are kept, refuses a value outside 1 to 14, saves a valid
    /// one, and keeps it when another panel is saved.
    /// </summary>
    [Fact]
    public async Task TheWhatsAppRetentionPanelIsShownOnlyWhereTheReaderIsConfiguredAndKeepsItsDays()
    {
        using var plain = new IntakeWebApplicationFactory();
        using var plainClient = IntakeWebDriver.CreateClient(plain);
        var plainHtml = await GetPageAsync(plainClient);
        Assert.DoesNotContain("name=\"WhatsAppRetentionDays\"", plainHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=SaveWhatsApp", plainHtml, StringComparison.Ordinal);
        using var notFound = await plainClient.PostAsync(
            Route + "?handler=SaveWhatsApp",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Field(plainHtml, "__RequestVerificationToken"),
                ["WorkflowExpectedVersion"] = Field(plainHtml, "WorkflowExpectedVersion"),
                ["WorkflowOperationKey"] = Field(plainHtml, "WorkflowOperationKey"),
                ["WhatsAppRetentionDays"] = "3"
            }));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.UseSetting("WhatsApp:Readers:office1:Token", "retention-test-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*min=\"1\"[^>]*max=\"14\"[^>]*value=\"14\"", html);

        var form = WhatsAppForm(html, "20");
        using var refused = await client.PostAsync(Route + "?handler=SaveWhatsApp", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Contains(
            "WhatsApp retention must be between 1 and 14 days.",
            await refused.Content.ReadAsStringAsync(),
            StringComparison.Ordinal);

        using var saved = await client.PostAsync(
            Route + "?handler=SaveWhatsApp", new FormUrlEncodedContent(WhatsAppForm(html, "3")));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var after = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*value=\"3\"", after);

        // Saving the targets panel carries the stored retention, not the default.
        using var targets = await client.PostAsync(
            Route + "?handler=SaveTargets", new FormUrlEncodedContent(TargetsForm(after, "9")));
        Assert.Equal(HttpStatusCode.Redirect, targets.StatusCode);
        var final = await GetPageAsync(client);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*value=\"3\"", final);
        Assert.Matches("name=\"ChaseIntervalDays\"[^>]*value=\"9\"", final);
    }

    /// <summary>
    /// The WhatsApp panel carries the stored switch as the tick box
    /// "Automatic image intake", ticked while photos from chats linked to a
    /// contact are received into Image Intake. Saving the panel unticked
    /// turns the switch off, another panel's save keeps it off, and saving
    /// it ticked turns it on again. A deployment with no reader draws no box.
    /// </summary>
    [Fact]
    public async Task TheWhatsAppPanelTicksAutomaticImageIntakeAndSavesItWithThePanelAlone()
    {
        using var plain = new IntakeWebApplicationFactory();
        using var plainClient = IntakeWebDriver.CreateClient(plain);
        var plainHtml = await GetPageAsync(plainClient);
        Assert.DoesNotContain(AutomaticImageIntakeField, plainHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Automatic image intake", plainHtml, StringComparison.Ordinal);

        using var baseFactory = new IntakeWebApplicationFactory();
        using var factory = baseFactory.WithWebHostBuilder(
            builder => builder.UseSetting("WhatsApp:Readers:office1:Token", "automatic-intake-test-token"));
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        Assert.Matches(AutomaticImageIntakeTicked, html);
        Assert.Matches(
            "<label class=\"choice\"><input type=\"checkbox\" name=\"WhatsAppAutoIngestLinkedChatImages\"[^>]*> <span>Automatic image intake</span></label>",
            html);
        Assert.True(await StoredAutomaticImageIntakeAsync(factory));

        // An unticked box posts nothing, and the panel's save turns the switch off.
        using var off = await client.PostAsync(
            Route + "?handler=SaveWhatsApp",
            new FormUrlEncodedContent(WhatsAppForm(html, "14", automaticImageIntake: false)));
        Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
        var unticked = await GetPageAsync(client);
        Assert.Contains(AutomaticImageIntakeField, unticked, StringComparison.Ordinal);
        Assert.DoesNotMatch(AutomaticImageIntakeTicked, unticked);
        Assert.Matches("name=\"WhatsAppRetentionDays\"[^>]*value=\"14\"", unticked);
        Assert.False(await StoredAutomaticImageIntakeAsync(factory));

        // Another panel's save posts no box and keeps the switch as stored.
        using var targets = await client.PostAsync(
            Route + "?handler=SaveTargets", new FormUrlEncodedContent(TargetsForm(unticked, "9")));
        Assert.Equal(HttpStatusCode.Redirect, targets.StatusCode);
        var afterTargets = await GetPageAsync(client);
        Assert.DoesNotMatch(AutomaticImageIntakeTicked, afterTargets);
        Assert.False(await StoredAutomaticImageIntakeAsync(factory));

        using var on = await client.PostAsync(
            Route + "?handler=SaveWhatsApp",
            new FormUrlEncodedContent(WhatsAppForm(afterTargets, "14")));
        Assert.Equal(HttpStatusCode.Redirect, on.StatusCode);
        Assert.Matches(AutomaticImageIntakeTicked, await GetPageAsync(client));
        Assert.True(await StoredAutomaticImageIntakeAsync(factory));
    }

    private const string AutomaticImageIntakeField = "name=\"WhatsAppAutoIngestLinkedChatImages\"";

    private const string AutomaticImageIntakeTicked =
        "name=\"WhatsAppAutoIngestLinkedChatImages\"[^>]*checked=\"checked\"";

    private static async Task<bool> StoredAutomaticImageIntakeAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowConfigurationStore>();
        return (await store.GetCurrentAsync(CancellationToken.None)).WhatsAppAutoIngestLinkedChatImages;
    }

    // The form as a browser posts it: the box's field is present only while ticked.
    private static List<KeyValuePair<string, string>> WhatsAppForm(
        string html,
        string days,
        bool automaticImageIntake = true)
    {
        List<KeyValuePair<string, string>> form =
        [
            new("WorkflowExpectedVersion", Field(html, "WorkflowExpectedVersion")),
            new("WorkflowOperationKey", Field(html, "WorkflowOperationKey")),
            new("__RequestVerificationToken", Field(html, "__RequestVerificationToken")),
            new("WhatsAppRetentionDays", days)
        ];
        if (automaticImageIntake)
        {
            form.Add(new("WhatsAppAutoIngestLinkedChatImages", "true"));
        }

        return form;
    }
}
