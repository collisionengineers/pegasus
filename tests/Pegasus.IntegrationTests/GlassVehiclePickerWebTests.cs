using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.GlassRepairEstimateCallbackWebTests;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The vehicle picker in the Glass's window (round v65): a launch on a plate
/// Glass's does not know waits on the picker instead of the estimator, Use
/// this vehicle opens the estimator on the chosen row, and Open on a blank
/// vehicle opens it on a placeholder. Glass's tree answers are synthetic.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class GlassVehiclePickerWebTests
{
    private const string Listed = "?year=2009&month=6&make=" + GlassProviderFixture.TreeMakeKey
        + "&model=" + GlassProviderFixture.TreeModelKey;

    private static async Task<(Workspace Workspace, string Picker)> WaitingOnThePickerAsync()
    {
        var workspace = await Workspace.CreateAsync();
        workspace.AnswerPickerBlank = false;
        await workspace.ClaimLeaseAsync();
        GlassProviderFixture.ScriptUnknownPlate(workspace.Mva);
        GlassProviderFixture.ScriptTreeVehicle(workspace.Mva);

        using var launched = await workspace.LaunchAsync();
        Assert.Equal(HttpStatusCode.Redirect, launched.StatusCode);
        var picker = launched.Headers.Location!.OriginalString;
        Assert.StartsWith(VehicleRoute, picker, StringComparison.Ordinal);
        return (workspace, picker);
    }

    private static async Task<string> PageAsync(Workspace workspace, string address)
    {
        using var page = await workspace.Client.GetAsync(address);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        return await page.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// The launch waits on the picker: the session holds the account with no
    /// estimate, nothing is made at Glass's, and the page lists Glass's rows
    /// for the filters with a choice for each and both answers.
    /// </summary>
    [Fact]
    public async Task ALaunchOnAPlateGlassDoesNotKnowOpensThePicker()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;

        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, waiting.State);
        Assert.Null(waiting.ProviderEstimateId);
        Assert.Equal(0, workspace.Mva.Count("POST /index/unqualified-vehicle-insert"));
        Assert.Equal(0, workspace.Mva.Count("POST /ere/start-ere"));

        var html = await PageAsync(workspace, picker + Listed);

        Assert.Contains("data-glass-picker", html, StringComparison.Ordinal);
        Assert.Contains("data-picker-row=\"" + GlassProviderFixture.TreeNatCode + "\"", html, StringComparison.Ordinal);
        Assert.Contains("data-picker-row=\"" + GlassProviderFixture.TreeOtherNatCode + "\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"glass-picker-use\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"glass-picker-blank\"", html, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit", html, StringComparison.Ordinal);

        // The window's Go hands back to the picker while it waits.
        using var go = await workspace.Client.GetAsync(OpeningRoute + waiting.Id.ToString("D") + "?handler=Go");
        Assert.Equal(HttpStatusCode.Redirect, go.StatusCode);
        Assert.StartsWith(VehicleRoute, go.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    /// <summary>
    /// Use this vehicle: the chosen row's vehicle is made, the estimator opens
    /// on it, and the Case keeps the choice for its plate. The picker then
    /// hands on to the window, as the session no longer waits.
    /// </summary>
    [Fact]
    public async Task UseThisVehicleOpensTheEstimatorOnTheChosenVehicle()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;
        var form = FormFor(await PageAsync(workspace, picker + Listed), "Use");
        form["vehicle"] = GlassProviderFixture.TreeNatCode;

        using var used = await workspace.SettleAsync(
            await workspace.Client.PostAsync(picker + "?handler=Use", new FormUrlEncodedContent(form)));

        _ = ReadEstimator(used);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(GlassProviderFixture.TreeVehicleId, session.ProviderVehicleId);
        Assert.Equal(1, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
        var state = await workspace.ProviderStateAsync(session.Id);
        Assert.Equal(GlassProviderFixture.TreeNatCode, state.GetProperty("natCode").GetString());

        await using (var scope = workspace.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var kept = await context.Set<GlassVehicleChoiceEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(workspace.CaseId, kept.CaseId);
            Assert.Contains(GlassProviderFixture.TreeNatCode, kept.ChoiceJson, StringComparison.Ordinal);
        }

        using var again = await workspace.Client.GetAsync(picker);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.StartsWith(OpeningRoute, again.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    /// <summary>
    /// Use with no row chosen, or with a row Glass's does not list for the
    /// filters, goes back to the picker on the same filters and makes nothing.
    /// </summary>
    [Fact]
    public async Task UseWithoutAListedRowGoesBackToThePicker()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;
        var form = FormFor(await PageAsync(workspace, picker + Listed), "Use");

        form.Remove("vehicle");
        using (var none = await workspace.Client.PostAsync(picker + "?handler=Use", new FormUrlEncodedContent(form)))
        {
            Assert.Equal(HttpStatusCode.Redirect, none.StatusCode);
            var back = none.Headers.Location!.OriginalString;
            Assert.StartsWith(VehicleRoute, back, StringComparison.Ordinal);
            Assert.Contains("year=2009", back, StringComparison.Ordinal);
            Assert.Contains("model=" + GlassProviderFixture.TreeModelKey, back, StringComparison.Ordinal);
        }

        form["vehicle"] = "999999999";
        using (var unlisted = await workspace.Client.PostAsync(picker + "?handler=Use", new FormUrlEncodedContent(form)))
        {
            Assert.Equal(HttpStatusCode.Redirect, unlisted.StatusCode);
            Assert.StartsWith(VehicleRoute, unlisted.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }

        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Equal(0, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
    }

    /// <summary>
    /// A picker left open after the Engineer finished editing and a colleague
    /// took the Case: neither answer makes anything, and the window hands back
    /// to the Case's estimate section with the launch refusal.
    /// </summary>
    [Theory]
    [InlineData("Use")]
    [InlineData("Blank")]
    public async Task APickAfterTheLeaseWasTakenOverHandsBackToTheCase(string handler)
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;
        var form = FormFor(await PageAsync(workspace, picker + Listed), handler);
        form["vehicle"] = GlassProviderFixture.TreeNatCode;
        await workspace.FinishEditingAsync();
        await workspace.HoldAsAnotherStaffMemberAsync();

        using var refused = await workspace.Client.PostAsync(
            picker + "?handler=" + handler, new FormUrlEncodedContent(form));

        await AssertHandsBackToTheEstimateSectionAsync(refused, workspace.CaseId);
        var waiting = Assert.Single(await workspace.SessionsAsync());
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(waiting));
        Assert.Equal(0, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
        Assert.Equal(0, workspace.Mva.Count("POST /index/unqualified-vehicle-insert"));
    }

    /// <summary>Open on a blank vehicle opens the estimator on a placeholder and keeps no choice.</summary>
    [Fact]
    public async Task OpenOnABlankVehicleOpensTheEstimatorOnAPlaceholder()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;
        var form = FormFor(await PageAsync(workspace, picker + Listed), "Blank");

        using var blank = await workspace.SettleAsync(
            await workspace.Client.PostAsync(picker + "?handler=Blank", new FormUrlEncodedContent(form)));

        _ = ReadEstimator(blank);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassProviderFixture.PlaceholderVehicleId, session.ProviderVehicleId);
        Assert.Equal(1, workspace.Mva.Count("POST /index/unqualified-vehicle-insert"));
        Assert.Equal(0, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
        await using var scope = workspace.Services.CreateAsyncScope();
        await using var context = await scope.ServiceProvider
            .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
            .CreateDbContextAsync();
        Assert.False(await context.Set<GlassVehicleChoiceEntity>().AnyAsync());
    }
}
