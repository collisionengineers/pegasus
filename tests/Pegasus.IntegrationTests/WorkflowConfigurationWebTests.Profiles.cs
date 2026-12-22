using System.Net;
using System.Text.RegularExpressions;
using Pegasus.Core.Workflow;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Workflow profiles on Administration › Workflow configuration: a row
/// for each workflow profile, its nine switches, its Principals and its own
/// Save, and a last row that adds one.
/// </summary>
public sealed partial class WorkflowConfigurationWebTests
{
    private static readonly string[] ProfileSwitchNames =
    [
        "Requires.ClaimantName", "Requires.ClaimNumber", "Requires.VehicleRegistration", "Requires.VehicleMake",
        "Requires.VehicleModel", "Requires.VehicleMileage", "Requires.IncidentDate", "Requires.InspectionAddress",
        "Requires.Images"
    ];

    private static readonly string DefaultKey = WorkflowProfile.DefaultId.ToString("D");

    [Fact]
    public async Task TheDefaultProfileKeepsItsNameAndCannotBeRemoved()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);

        Assert.Contains(">Workflow profiles</h2>", html, StringComparison.Ordinal);
        Assert.Contains(">Required before Review</th>", html, StringComparison.Ordinal);
        Assert.Contains(">Create audit prompt</th>", html, StringComparison.Ordinal);
        Assert.Contains(">Create audit prompt on Audits</th>", html, StringComparison.Ordinal);
        var standing = ProfileRowHtml(html, DefaultKey);
        Assert.Contains("<span>Default</span>", standing, StringComparison.Ordinal);
        Assert.DoesNotContain("type=\"text\"", standing, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=RemoveProfile", standing, StringComparison.Ordinal);
        Assert.Equal(ProfileSwitchNames, TickedOf(standing));
        var principals = await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM Principals WHERE WorkflowProfileId = '{DefaultKey}';");
        Assert.Matches($"<td data-profile-principals>{principals}</td>", standing);

        // Neither a renamed nor a removed Default is the page's post.
        var rename = ProfileFields(standing, html);
        rename["profileName"] = "Standard";
        using (var refused = await PostProfileAsync(client, "SaveProfile", rename))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        using (var refused = await PostProfileAsync(client, "RemoveProfile", ProfileFields(standing, html)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Equal((1, "Default"), await StoredProfileAsync(factory, DefaultKey));
    }

    /// <summary>
    /// The last row starts with the Default's answers as stored and adds a
    /// profile; its own row then changes it and, unused, removes it.
    /// </summary>
    [Fact]
    public async Task AProfileIsAddedChangedAndRemoved()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        var defaults = ProfileFields(ProfileRowHtml(html, DefaultKey), html, "Requires.VehicleMileage");
        Assert.Equal("never", defaults["createAuditPrompt"]);
        Assert.Equal("never", defaults["standaloneAuditPrompt"]);
        defaults["createAuditPrompt"] = "on_total_loss";
        defaults["standaloneAuditPrompt"] = "always";
        using (var saved = await PostProfileAsync(client, "SaveProfile", defaults))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        html = await GetPageAsync(client);
        Assert.Contains("Workflow settings saved.", html, StringComparison.Ordinal);
        var empty = ProfileRowHtml(html, "new");
        Assert.Equal(ProfileSwitchNames.Where(name => name != "Requires.VehicleMileage"), TickedOf(empty));
        Assert.DoesNotContain("handler=RemoveProfile", empty, StringComparison.Ordinal);

        // Every switch off is a profile like any other.
        var added = ProfileFields(empty, html, ProfileSwitchNames);
        Assert.Equal("on_total_loss", added["createAuditPrompt"]);
        Assert.Equal("always", added["standaloneAuditPrompt"]);
        added["profileName"] = "  Images by link  ";
        var key = added["profileId"];
        using (var saved = await PostProfileAsync(client, "SaveProfile", added))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        html = await GetPageAsync(client);
        var row = ProfileRowHtml(html, key);
        Assert.Empty(TickedOf(row));
        Assert.Contains("value=\"Images by link\"", row, StringComparison.Ordinal);
        Assert.Contains("<td data-profile-principals>0</td>", row, StringComparison.Ordinal);
        Assert.Contains("handler=RemoveProfile", row, StringComparison.Ordinal);

        var changed = ProfileFields(row, html);
        Assert.Equal("on_total_loss", changed["createAuditPrompt"]);
        changed["createAuditPrompt"] = "always";
        changed["standaloneAuditPrompt"] = "on_total_loss";
        changed["profileName"] = "Images wanted";
        changed["Requires.Images"] = "true";
        using (var saved = await PostProfileAsync(client, "SaveProfile", changed))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        Assert.Equal((2, "Images wanted"), await StoredProfileAsync(factory, key));
        html = await GetPageAsync(client);
        row = ProfileRowHtml(html, key);
        Assert.Equal("Requires.Images", Assert.Single(TickedOf(row)));
        Assert.Equal("always", ProfileFields(row, html)["createAuditPrompt"]);
        Assert.Equal("on_total_loss", ProfileFields(row, html)["standaloneAuditPrompt"]);

        using (var removed = await PostProfileAsync(client, "RemoveProfile", ProfileFields(row, html)))
        {
            Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        }

        Assert.DoesNotContain($"data-workflow-profile=\"{key}\"", await GetPageAsync(client), StringComparison.Ordinal);
    }

    /// <summary>A missing or repeated name is refused with its own sentence, and the row keeps what was typed.</summary>
    [Theory]
    [InlineData("", "Enter a name.")]
    [InlineData("DEFAULT", "That name is already used by a workflow profile.")]
    public async Task ARefusedNameKeepsTheRowAsTyped(string name, string sentence)
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        var fields = ProfileFields(ProfileRowHtml(html, "new"), html, "Requires.ClaimNumber");
        fields["profileName"] = name;
        fields["createAuditPrompt"] = "always";
        fields["standaloneAuditPrompt"] = "on_total_loss";

        using var refused = await PostProfileAsync(client, "SaveProfile", fields);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        var page = WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync());
        Assert.Contains(sentence, page, StringComparison.Ordinal);
        var row = ProfileRowHtml(page, "new");
        Assert.Contains($"value=\"{name}\"", row, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", row, StringComparison.Ordinal);
        Assert.Equal(ProfileSwitchNames.Where(item => item != "Requires.ClaimNumber"), TickedOf(row));
        Assert.Equal("always", ProfileFields(row, page)["createAuditPrompt"]);
        Assert.Equal("on_total_loss", ProfileFields(row, page)["standaloneAuditPrompt"]);
        Assert.Equal(3, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WorkflowProfiles;"));
    }

    /// <summary>
    /// A row saved over another save of the same row is refused with the
    /// reload sentence; a post that leaves a switch or its version out, or
    /// answers either with something unreadable, is not the page's.
    /// </summary>
    [Fact]
    public async Task AStaleRowAndAnUnansweredSwitchSaveNothing()
    {
        using var factory = new IntakeWebApplicationFactory();
        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        var row = ProfileRowHtml(html, DefaultKey);
        foreach (var (name, posted) in new (string, string?)[]
        {
            ("Requires.Images", null), ("Requires.Images", ""), ("Requires.Images", "perhaps"),
            ("createAuditPrompt", null), ("createAuditPrompt", ""), ("createAuditPrompt", "sometimes"),
            ("standaloneAuditPrompt", null), ("standaloneAuditPrompt", ""), ("standaloneAuditPrompt", "sometimes"),
            ("profileVersion", null), ("profileVersion", ""), ("profileVersion", "first")
        })
        {
            var unreadable = ProfileFields(row, html);
            Assert.True(unreadable.Remove(name));
            if (posted is not null) unreadable[name] = posted;
            using var refused = await PostProfileAsync(client, "SaveProfile", unreadable);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        Assert.Equal((1, "Default"), await StoredProfileAsync(factory, DefaultKey));

        // A ticked box posts its own answer before the hidden one, as a browser sends them.
        var asTicked = ProfileFields(row, html)
            .SelectMany(field => field.Value == "true" ? [field, new(field.Key, "false")] : new[] { field });
        using (var saved = await PostProfileAsync(client, "SaveProfile", asTicked))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        }

        var stale = ProfileFields(row, html, "Requires.Images");
        stale["profileOperationKey"] = Guid.NewGuid().ToString("N");
        using (var refused = await PostProfileAsync(client, "SaveProfile", stale))
        {
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(
                "Workflow settings changed. Reload the page before trying again.",
                await refused.Content.ReadAsStringAsync(),
                StringComparison.Ordinal);
        }

        Assert.Equal((2, "Default"), await StoredProfileAsync(factory, DefaultKey));
        Assert.True(await (await factory.DatabaseAsync).ScalarAsync<bool>(
            $"SELECT RequireImages FROM WorkflowProfiles WHERE Id = '{DefaultKey}';"));
    }

    /// <summary>A profile a Principal uses offers no Remove, and a post of it is refused.</summary>
    [Fact]
    public async Task AProfileAPrincipalUsesIsNotRemoved()
    {
        using var factory = new IntakeWebApplicationFactory();
        var profileId = Guid.NewGuid();
        await using (var context = await (await factory.DatabaseAsync).CreateContextAsync())
        {
            context.WorkflowProfiles.Add(new() { Id = profileId, Name = "In use", Version = 1 });
            var principal = context.Principals.OrderBy(item => item.Code).First();
            principal.WorkflowProfileId = profileId;
            await context.SaveChangesAsync();
        }

        using var client = IntakeWebDriver.CreateClient(factory);
        var html = await GetPageAsync(client);
        var row = ProfileRowHtml(html, profileId.ToString("D"));
        Assert.Contains("<td data-profile-principals>1</td>", row, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=RemoveProfile", row, StringComparison.Ordinal);

        using var refused = await PostProfileAsync(client, "RemoveProfile", ProfileFields(row, html));

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal((1, "In use"), await StoredProfileAsync(factory, profileId.ToString("D")));
    }

    /// <summary>The row of one profile by its identity, or of the last row as "new".</summary>
    private static string ProfileRowHtml(string html, string key)
    {
        var row = Regex.Match(html, "<tr data-workflow-profile=\"" + Regex.Escape(key) + "\">[\\s\\S]*?</tr>");
        Assert.True(row.Success, $"The page has no row for the profile {key}.");
        return row.Value;
    }

    /// <summary>The switches a row has on, in its own order.</summary>
    private static string[] TickedOf(string row) =>
    [
        .. Regex.Matches(row, "<input type=\"checkbox\" name=\"(?<name>[^\"]+)\"[^>]*>")
            .Where(tag => tag.Value.Contains(" checked", StringComparison.Ordinal))
            .Select(tag => tag.Groups["name"].Value)
    ];

    /// <summary>What a row's Save posts, with the given switches turned off.</summary>
    private static Dictionary<string, string> ProfileFields(string row, string html, params string[] off)
    {
        var save = Regex.Replace(row, "<form[^>]*handler=RemoveProfile[\\s\\S]*?</form>", string.Empty);
        var ticked = TickedOf(save).Except(off).ToHashSet(StringComparer.Ordinal);
        var fields = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Field(html, "__RequestVerificationToken"),
            ["createAuditPrompt"] = Selected("createAuditPrompt"),
            ["standaloneAuditPrompt"] = Selected("standaloneAuditPrompt")
        };
        foreach (var name in new[] { "profileId", "profileVersion", "profileOperationKey", "profileName" })
        {
            fields[name] = Field(save, name);
        }

        foreach (var name in ProfileSwitchNames)
        {
            fields[name] = ticked.Contains(name) ? "true" : "false";
        }

        return fields;

        string Selected(string name) => Regex.Match(
            save, $"<select name=\"{name}\"[\\s\\S]*?<option value=\"([^\"]+)\" selected").Groups[1].Value;
    }

    private static Task<HttpResponseMessage> PostProfileAsync(
        HttpClient client, string handler, IEnumerable<KeyValuePair<string, string>> fields) =>
        client.PostAsync($"{Route}?handler={handler}", new FormUrlEncodedContent(fields));

    private static async Task<(int Version, string Name)> StoredProfileAsync(IntakeWebApplicationFactory factory, string key)
    {
        var database = await factory.DatabaseAsync;
        return (
            await database.ScalarAsync<int>($"SELECT Version FROM WorkflowProfiles WHERE Id = '{key}';"),
            await database.ScalarAsync<string>($"SELECT Name FROM WorkflowProfiles WHERE Id = '{key}';"));
    }
}
