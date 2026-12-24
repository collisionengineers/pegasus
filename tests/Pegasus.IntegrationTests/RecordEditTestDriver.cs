using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The edit session of a record other than a Case (a Triage Case, a Vehicle images record, an
/// Unidentified item) driven as its page drives it: Edit is pressed from the form the page draws,
/// and every save carries the token the page then holds.
/// </summary>
internal static class RecordEditTestDriver
{
    /// <summary>The page of the record a scope kind names.</summary>
    public static string Address(EditScopeKind kind, Guid recordId) => kind switch
    {
        EditScopeKind.Triage => $"/Cases/{recordId:D}",
        EditScopeKind.ImageIntake => $"/VehicleImages/{recordId:D}",
        EditScopeKind.Unidentified => $"/Unidentified/{recordId:D}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// The record in edit mode: a page already resuming the viewer's own scope as it stands,
    /// otherwise the page Edit answers with.
    /// </summary>
    public static async Task<(string Token, string Html)> PressEditAsync(HttpClient client, string address)
    {
        var opened = await IntakeWebDriver.GetHtmlAsync(client, address);
        if (EditToken(opened) is { } held)
        {
            return (held, opened);
        }

        var form = Regex.Match(
            opened,
            "<form\\b[^>]*data-record-edit-form[^>]*>.*?</form>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(form.Success, $"{address} offers no Edit.");
        var action = Regex.Match(form.Value, "\\baction=\"(?<value>[^\"]*)\"", RegexOptions.CultureInvariant);
        Assert.True(action.Success, "The Edit form names no action.");
        using var response = await client.PostAsync(
            WebUtility.HtmlDecode(action.Groups["value"].Value),
            new FormUrlEncodedContent(HiddenFields(form.Value)));
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var token = EditToken(html);
        Assert.True(token is not null, $"{address} did not open for editing.");
        return (token!, html);
    }

    /// <summary>The scope token the page holds; null while it is read only.</summary>
    public static string? EditToken(string html)
    {
        var form = Regex.Match(
            html,
            "<form\\b[^>]*data-edit-heartbeat\\b[^>]*>.*?</form>",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return form.Success ? HiddenFields(form.Value)["editLeaseToken"] : null;
    }

    /// <summary>One of the page's posts; <paramref name="script"/> marks it as its script's fetch.</summary>
    public static async Task<HttpResponseMessage> PostAsync(
        HttpClient client,
        string address,
        string handler,
        Dictionary<string, string> fields,
        bool script = false)
    {
        fields["__RequestVerificationToken"] = await IntakeWebDriver.GetAntiforgeryTokenAsync(client);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{address}?handler={handler}")
        {
            Content = new FormUrlEncodedContent(fields)
        };
        if (script)
        {
            request.Headers.Add("X-Requested-With", "fetch");
        }
        return await client.SendAsync(request);
    }

    /// <summary>A scope another person, or the connector, holds on the record.</summary>
    public static async Task<EditScopeLease> ClaimAsAsync(
        WebApplicationFactory<Program> factory,
        EditScopeKind kind,
        Guid recordId,
        ActionActor actor,
        long expectedVersion = 0)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(kind, recordId, expectedVersion, actor, $"record-edit-test:{Guid.NewGuid():N}"),
            CancellationToken.None);
    }

    /// <summary>One change made under an edit of its own: the record is claimed for it and given back after.</summary>
    public static async Task<T> EditOnceAsync<T>(
        IServiceProvider services, EditScopeKind kind, Guid recordId, ActionActor actor, Func<string, Task<T>> change)
    {
        var scopes = services.GetRequiredService<IEditScopeLeases>();
        var lease = await scopes.ClaimAsync(
            new(kind, recordId, 0, actor, $"record-edit-once:{Guid.NewGuid():N}"), CancellationToken.None);
        var result = await change(lease.Token);
        try
        {
            await scopes.ReleaseAsync(
                new(kind, recordId, actor, $"record-edit-once-release:{Guid.NewGuid():N}", lease.Token),
                CancellationToken.None);
        }
        catch (EditScopeExpiredException)
        {
            // The change closed the record, which ended the edit with it.
        }
        return result;
    }

    /// <summary>
    /// Polls the record, as the holder reads it, until a request is pending; the begin call must
    /// still be waiting.
    /// </summary>
    public static async Task<CaseEditRequestSnapshot> WaitForPendingRequestAsync(
        WebApplicationFactory<Program> factory,
        EditScopeKind kind,
        Guid recordId,
        ActionActor holder,
        Task<HttpResponseMessage> call)
    {
        var giveUpAtUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            if (call.IsCompleted)
            {
                using var early = await call;
                Assert.Fail("The begin call answered before it raised a request: " + await early.Content.ReadAsStringAsync());
            }
            await using (var scope = factory.Services.CreateAsyncScope())
            {
                var view = await scope.ServiceProvider.GetRequiredService<IEditScopeRequests>().ReadRequestAsync(
                    kind, recordId, holder, CancellationToken.None);
                if (view.Request is { Answer: null } request && view.RequestIsPending)
                {
                    return request;
                }
            }
            Assert.True(DateTime.UtcNow < giveUpAtUtc, "No request to edit was raised.");
            await Task.Delay(50);
        }
    }

    /// <summary>Who holds the record now; null when nobody does.</summary>
    public static async Task<string?> HolderAsync(
        WebApplicationFactory<Program> factory, EditScopeKind kind, Guid recordId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IEditScopeLeases>().GetActiveAsync(
            kind,
            recordId,
            ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]),
            CancellationToken.None))?.Holder;
    }

    private static Dictionary<string, string> HiddenFields(string form)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match input in Regex.Matches(form, "<input\\b[^>]*>", RegexOptions.CultureInvariant))
        {
            var name = Regex.Match(input.Value, "\\bname=\"(?<value>[^\"]*)\"", RegexOptions.CultureInvariant);
            var value = Regex.Match(input.Value, "\\bvalue=\"(?<value>[^\"]*)\"", RegexOptions.CultureInvariant);
            fields[WebUtility.HtmlDecode(name.Groups["value"].Value)] = WebUtility.HtmlDecode(value.Groups["value"].Value);
        }
        return fields;
    }
}
