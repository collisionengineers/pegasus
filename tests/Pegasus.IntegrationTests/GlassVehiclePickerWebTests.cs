using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.GlassRepairEstimateCallbackWebTests;
using GlassLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession;
using VehicleLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Vehicle;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Glass's window waits on the picker when the plate search cannot
/// identify a vehicle. Use this vehicle opens the estimator on the chosen
/// row. Open on a blank vehicle opens it on a placeholder. Glass's tree
/// answers are synthetic.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class GlassVehiclePickerWebTests
{
    private const string Listed = "?year=2009&month=6&make=" + GlassProviderFixture.TreeMakeKey
        + "&model=" + GlassProviderFixture.TreeModelKey;

    private const string Van = "?year=2018&month=3&make=" + GlassProviderFixture.VanMakeKey
        + "&model=" + GlassProviderFixture.VanModelKey;

    private const string Motorcycle = "?year=2024&month=3&make=" + GlassProviderFixture.MotorcycleMakeKey
        + "&model=" + GlassProviderFixture.MotorcycleModelKey + "&body=00881122&doors=0";

    /// <summary>The eight columns the operator approved (round v65, J and the second round).</summary>
    private static readonly string[] Headings =
    [
        GlassLabels.Derivative, GlassLabels.OnSale, VehicleLabels.BodyType, GlassLabels.Doors,
        VehicleLabels.EngineCc, GlassLabels.Power, VehicleLabels.Transmission, VehicleLabels.Fuel,
    ];

    /// <summary>
    /// A launch waiting on the picker. Only a Use check scripts the tree
    /// vehicle: its detail form replaces the placeholder's, which a Blank
    /// check's launch must still prove.
    /// </summary>
    private static async Task<(Workspace Workspace, string Picker)> WaitingOnThePickerAsync(
        bool treeVehicle = true, string? caseType = null)
    {
        var workspace = await Workspace.CreateAsync();
        if (caseType is not null)
        {
            await using var scope = workspace.Services.CreateAsyncScope();
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
            {
                WorkId = workspace.CaseId,
                FieldPath = AssessmentVocabulary.VehicleType,
                Value = caseType,
                RecordedByKind = "Staff",
                RecordedBy = Guid.NewGuid().ToString("D"),
                RecordedAtUtc = IntakeWebApplicationFactory.FixedUtcNow
            });
            await context.SaveChangesAsync();
        }

        workspace.AnswerPickerBlank = false;
        await workspace.ClaimLeaseAsync();
        GlassProviderFixture.ScriptUnknownPlate(workspace.Mva);
        var natCode = GlassProviderFixture.TreeNatCode;
        if (caseType == "van")
        {
            GlassProviderFixture.ScriptVanTree(workspace.Mva);
            natCode = GlassProviderFixture.VanNatCode;
        }
        if (caseType is "motorcycle" or "scooter")
        {
            GlassProviderFixture.ScriptCandidateMismatch(workspace.Mva);
            GlassProviderFixture.ScriptMotorcycleTree(workspace.Mva);
            natCode = GlassProviderFixture.MotorcycleNatCode;
        }
        if (treeVehicle)
        {
            GlassProviderFixture.ScriptTreeVehicle(workspace.Mva, natCode);
        }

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
        Assert.Contains($"Glass's does not know {GlassProviderFixture.Registration}. Choose the vehicle.",
            WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.Contains("data-picker-row=\"" + GlassProviderFixture.TreeNatCode + "\"", html, StringComparison.Ordinal);
        Assert.Contains("data-picker-row=\"" + GlassProviderFixture.TreeOtherNatCode + "\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"glass-picker-use\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"glass-picker-blank\"", html, StringComparison.Ordinal);
        Assert.Contains("data-auto-submit", html, StringComparison.Ordinal);
        Assert.Contains(
            "<noscript><button type=\"submit\" class=\"btn\">" + GlassLabels.Apply + "</button></noscript>",
            html,
            StringComparison.Ordinal);
        foreach (var heading in Headings)
        {
            Assert.Contains(">" + heading + "</th>", html, StringComparison.Ordinal);
        }

        // The window's Go hands back to the picker while it waits.
        using var go = await workspace.Client.GetAsync(OpeningRoute + waiting.Id.ToString("D") + "?handler=Go");
        Assert.Equal(HttpStatusCode.Redirect, go.StatusCode);
        Assert.StartsWith(VehicleRoute, go.Headers.Location!.OriginalString, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvenOneRowOnTheMotorcycleTreeNeedsAChoice()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync(caseType: "scooter");
        await using var disposing = workspace;
        var html = await PageAsync(workspace, picker + Motorcycle + "&engine=155");

        Assert.Contains("<p class=\"glass-picker-lead\">Choose the vehicle.</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"body\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"doors\"", html, StringComparison.Ordinal);
        Assert.Contains("data-picker-count=\"1\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"glass-picker-blank\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("checked=", html, StringComparison.Ordinal);
        foreach (var heading in Headings)
        {
            Assert.Contains(">" + heading + "</th>", html, StringComparison.Ordinal);
        }
        Assert.Equal(0, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
    }

    /// <summary>
    /// Use this vehicle: the chosen row's vehicle is made, the estimator opens
    /// on it, and the Case keeps the choice for its plate. The picker then
    /// hands on to the window, as the session no longer waits.
    /// </summary>
    [Theory]
    [InlineData(null, "Car", "10")]
    [InlineData("van", "Van", "20")]
    [InlineData("motorcycle", "Motorcycle", "30")]
    [InlineData("scooter", "Scooter", "30")]
    public async Task UseThisVehicleOpensTheEstimatorOnTheChosenVehicle(string? caseType, string label, string tree)
    {
        var (workspace, picker) = await WaitingOnThePickerAsync(caseType: caseType);
        await using var disposing = workspace;
        var (filters, natCode) = tree switch
        {
            "20" => (Van + "&body=" + GlassProviderFixture.VanBodyKey + "&doors=5&fuel=00900012&transmission=00900015&engine=2.0",
                GlassProviderFixture.VanNatCode),
            "30" => (Motorcycle, GlassProviderFixture.MotorcycleNatCode),
            _ => (Listed, GlassProviderFixture.TreeNatCode)
        };
        var html = await PageAsync(workspace, picker + filters + "&type=10");
        Assert.Contains(">" + label + "</option>", html, StringComparison.Ordinal);
        if (tree == "20")
        {
            Assert.Contains("data-picker-count=\"249\"", html, StringComparison.Ordinal);
        }
        if (tree == "30")
        {
            Assert.Contains("data-picker-count=\"5\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("checked=", html, StringComparison.Ordinal);
        }
        Assert.Contains("data-picker-row=\"" + natCode + "\"", html, StringComparison.Ordinal);
        var form = FormFor(html, "Use");
        form["type"] = "10";
        form["vehicle"] = natCode;

        using var used = await workspace.SettleAsync(
            await workspace.Client.PostAsync(picker + "?handler=Use", new FormUrlEncodedContent(form)));

        _ = ReadEstimator(used);
        var session = Assert.Single(await workspace.SessionsAsync());
        Assert.Equal(GlassRepairEstimateSessionState.Active, session.State);
        Assert.Equal(GlassProviderFixture.TreeVehicleId, session.ProviderVehicleId);
        Assert.Equal(1, workspace.Mva.Count(GlassProviderFixture.TreeCreate));
        var state = await workspace.ProviderStateAsync(session.Id);
        Assert.Equal(natCode, state.GetProperty("natCode").GetString());

        await using (var scope = workspace.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            var kept = await context.Set<GlassVehicleChoiceEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(workspace.CaseId, kept.CaseId);
            var choice = GlassVehicleChoiceJson.Read(kept.Registration, kept.ChoiceJson);
            Assert.NotNull(choice);
            Assert.Equal(natCode, choice.NatCode);
            Assert.Equal(tree, choice.Query.VehicleType);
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenOnABlankVehicleOpensTheEstimatorOnAPlaceholder(bool van)
    {
        var (workspace, picker) = await WaitingOnThePickerAsync(treeVehicle: false, caseType: van ? "van" : null);
        await using var disposing = workspace;
        var html = await PageAsync(workspace, picker + (van ? Van : Listed));
        if (van)
        {
            Assert.Contains("data-picker-count=\"too-many\"", html, StringComparison.Ordinal);
            Assert.Contains(">Long panel</option>", html, StringComparison.Ordinal);
            Assert.DoesNotContain("data-picker-row=", html, StringComparison.Ordinal);
            Assert.Equal(0, workspace.Mva.Count(GlassProviderFixture.TreeRowsRoute));
        }
        var form = FormFor(html, "Blank");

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

    public static TheoryData<string, string, long> EveryAnswer() => new()
    {
        { "list", Listed, 2 },
        { "0", Listed, 0 },
        { "too-many", "?year=2009&month=6&make=" + GlassProviderFixture.TreeMakeKey + "&model=", 2 },
        { "month", "?year=2009&month=&make=" + GlassProviderFixture.TreeMakeKey + "&model=" + GlassProviderFixture.TreeModelKey, 2 },
        { "year", "?year=&month=6&make=" + GlassProviderFixture.TreeMakeKey + "&model=" + GlassProviderFixture.TreeModelKey, 2 },
    };

    /// <summary>
    /// Open on a blank vehicle is offered, and works with no row chosen,
    /// whatever the picker answers: a list, no vehicle, too many, no month or
    /// no year.
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryAnswer))]
    public async Task OpenOnABlankVehicleWorksInEveryAnswer(string answer, string filters, long count)
    {
        var (workspace, picker) = await WaitingOnThePickerAsync(treeVehicle: false);
        await using var disposing = workspace;
        GlassProviderFixture.ScriptTree(workspace.Mva, count);
        var html = await PageAsync(workspace, picker + filters);
        Assert.Contains("data-picker-count=\"" + (answer == "list" ? "2" : answer) + "\"", html, StringComparison.Ordinal);
        if (answer == "year")
        {
            Assert.Contains(GlassLabels.YearNeeded, html, StringComparison.Ordinal);
            Assert.DoesNotContain(GlassLabels.MonthNeeded, html, StringComparison.Ordinal);
        }
        Assert.Contains(GlassLabels.OpenBlank, html, StringComparison.Ordinal);
        var form = FormFor(html, "Blank");
        Assert.False(form.ContainsKey("vehicle"));

        using var blank = await workspace.SettleAsync(
            await workspace.Client.PostAsync(picker + "?handler=Blank", new FormUrlEncodedContent(form)));

        _ = ReadEstimator(blank);
        Assert.Equal(GlassProviderFixture.PlaceholderVehicleId, Assert.Single(await workspace.SessionsAsync()).ProviderVehicleId);
    }

    /// <summary>Another member of staff can neither see the picker nor answer it.</summary>
    [Fact]
    public async Task AnotherMemberOfStaffGetsNotFound()
    {
        var (workspace, picker) = await WaitingOnThePickerAsync();
        await using var disposing = workspace;
        var form = FormFor(await PageAsync(workspace, picker + Listed), "Blank");
        var stranger = Guid.NewGuid().ToString("D");

        using var look = new HttpRequestMessage(HttpMethod.Get, picker + Listed);
        look.Headers.Add("X-Test-Subject", stranger);
        using var looked = await workspace.Client.SendAsync(look);
        using var answer = new HttpRequestMessage(HttpMethod.Post, picker + "?handler=Blank")
        {
            Content = new FormUrlEncodedContent(form),
        };
        answer.Headers.Add("X-Test-Subject", stranger);
        using var answered = await workspace.Client.SendAsync(answer);

        Assert.Equal(HttpStatusCode.NotFound, looked.StatusCode);
        Assert.True(answered.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest,
            $"A stranger's answer is refused, not {answered.StatusCode}.");
        Assert.True(GlassVehiclePick.AwaitsVehiclePick(Assert.Single(await workspace.SessionsAsync())));
        Assert.Equal(0, workspace.Mva.Count("POST /index/unqualified-vehicle-insert"));
    }
}
