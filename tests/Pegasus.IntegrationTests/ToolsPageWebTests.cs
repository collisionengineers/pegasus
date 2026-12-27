using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Vehicle;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Tools page (docs/product/vehicle-checks-and-valuations.md Tools page),
/// driven through the real page and Core with the providers replaced: looking
/// up is a GET, the charged asks are POSTs of their own, and nothing is read
/// from a Case.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class ToolsPageWebTests
{
    private const string Registration = "AB12CDE";
    private const string LookedUp = "/Tools?registration=ab12%20cde";

    [Theory]
    [InlineData("Administrator")]
    [InlineData("Engineer")]
    [InlineData("User")]
    public async Task EveryStaffRoleHasToolsOnTheRail(string role)
    {
        using var host = new ToolsHost(role);

        var html = await host.GetAsync("/Tools");

        Assert.Matches(
            "<a (?=[^>]*href=\"/Tools\")(?=[^>]*aria-current=\"page\")[^>]*>\\s*<svg[^>]*><use href=\"[^\"]*#icon-wrench\"",
            html);
    }

    [Fact]
    public async Task OpeningThePageAsksNobody()
    {
        using var host = new ToolsHost();

        var html = await host.GetAsync("/Tools");

        Assert.Contains(OperatorLabels.VehicleLookup.NotYetLookedUp, html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-history", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-calculator", html, StringComparison.Ordinal);
        Assert.DoesNotContain(OperatorLabels.Tools.EnterRegistration, html, StringComparison.Ordinal);
        Assert.Equal(0, host.Lookup.Calls);
        host.AssertNothingCharged();
    }

    [Theory]
    [InlineData("empty", "")]
    [InlineData("punctuation", "%20-%20")]
    public async Task WhatIsNotARegistrationSaysSo(string row, string typed)
    {
        _ = row;
        using var host = new ToolsHost();

        var html = await host.GetAsync("/Tools?registration=" + typed);

        Assert.Contains(OperatorLabels.Tools.EnterRegistration, html, StringComparison.Ordinal);
        Assert.Equal(0, host.Lookup.Calls);
    }

    [Fact]
    public async Task ALookupShowsTheVehicleAndOffersTheRest()
    {
        using var host = new ToolsHost();

        var html = await host.GetAsync(LookedUp);

        Assert.Equal(1, host.Lookup.Calls);
        Assert.Contains("Transit", html, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Vehicle.MileageSourceEstimated + " · ", html, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Vehicle.RunExperianCheck, html, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Tools.PercentageCalculator, html, StringComparison.Ordinal);
        var calculator = Regex.Match(html, "data-tools-calculator[\\s\\S]*?</section>").Value;
        Assert.Contains(CaseWorkspaceLabels.Settlement.SetInValuation, calculator, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Estimate.TargetPercentOfValue, calculator, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Tools.TargetRepairCost, calculator, StringComparison.Ordinal);
        Assert.Contains(OperatorLabels.Tools.TargetRepairCostExVat, calculator, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Frame.EngineersValue, calculator, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Valuation.PreviousTotalLoss, calculator, StringComparison.Ordinal);
        Assert.Contains("data-vat-percent=\"20\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Frame.RepairCostOfValue, calculator, StringComparison.Ordinal);
        Assert.DoesNotContain("salvage", calculator, StringComparison.OrdinalIgnoreCase);
        var target = Regex.Match(calculator, "<input[^>]*data-tools-target[^>]*>").Value;
        Assert.Contains("min=\"1\" max=\"100\"", target, StringComparison.Ordinal);
        Assert.DoesNotContain("value=", target, StringComparison.Ordinal);
        Assert.Equal(4, Regex.Count(html, "data-tools-source="));
        host.AssertNothingCharged();
    }

    [Theory]
    [InlineData("glasses", "Glasses", false)]
    [InlineData("brego", "Brego", false)]
    [InlineData("cazana", "Cazana", true)]
    [InlineData("cap", "Cap", true)]
    public async Task EachGuideSaysWhetherItsLookupIsPaid(string row, string source, bool paid)
    {
        _ = row;
        using var host = new ToolsHost(connected: false);

        var html = await host.GetAsync(LookedUp);

        var cells = Regex.Match(html, "data-tools-source=\"" + source + "\"[\\s\\S]*?</th>").Value;
        Assert.Contains(paid ? OperatorLabels.Tools.PaidLookup : OperatorLabels.Tools.FreeLookup, cells, StringComparison.Ordinal);
        Assert.DoesNotContain(paid ? OperatorLabels.Tools.FreeLookup : OperatorLabels.Tools.PaidLookup, cells, StringComparison.Ordinal);
        Assert.Contains(paid ? "tools-cost--paid" : "tools-cost--free", cells, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("connected", true)]
    [InlineData("unconnected", false)]
    public async Task PreviousTotalLossIsOfferedUntickedWithoutStoringAnything(string row, bool connected)
    {
        _ = row;
        using var host = new ToolsHost(connected: connected);

        var html = await host.GetAsync(LookedUp);

        var toggle = Regex.Match(html, "<input[^>]*data-tools-ptl-toggle[^>]*>").Value;
        Assert.Contains("type=\"checkbox\"", toggle, StringComparison.Ordinal);
        Assert.DoesNotContain("checked", toggle, StringComparison.Ordinal);
        var choices = Regex.Matches(html, "<input[^>]*data-tools-ptl-choice[^>]*>");
        Assert.Equal(2, choices.Count);
        Assert.All(choices, choice => Assert.Contains("disabled", choice.Value, StringComparison.Ordinal));
        Assert.Contains("data-preselect=\"20\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARegistrationNeitherServiceKnowsOffersNothingElse()
    {
        using var host = new ToolsHost();
        host.Lookup.Outcome = VehicleLookupOutcome.NotFound;

        var html = await host.GetAsync(LookedUp);

        Assert.Contains("Not found for " + Registration, html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-history", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-source=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-calculator", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnconnectedSourcesSaySoAndOfferNoButton()
    {
        using var host = new ToolsHost(connected: false);

        var html = await host.GetAsync(LookedUp);

        Assert.Contains(OperatorLabels.CaseWorkspace.ExperianSeamCondition, html, StringComparison.Ordinal);
        Assert.DoesNotContain(CaseWorkspaceLabels.Vehicle.RunExperianCheck, html, StringComparison.Ordinal);
        Assert.Contains(CaseWorkspaceLabels.Valuation.UnavailableLead(ValuationSource.Brego), html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-tools-value", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APaidAskNeverRunsFromAGet()
    {
        using var host = new ToolsHost();

        using var history = await host.Client.GetAsync($"/Tools?handler=History&registration={Registration}");
        using var value = await host.Client.GetAsync(
            $"/Tools?handler=Value&registration={Registration}&source=Brego&mileage=1000");

        host.AssertNothingCharged();
    }

    [Fact]
    public async Task TheExperianCheckAnswersTheScriptWithTheCaseWording()
    {
        using var host = new ToolsHost();
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync("History", token, script: true, ("registration", Registration));
        var root = await JsonAsync(answer);

        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(VehicleHistoryCheckNarrative.Clean, root.GetProperty("text").GetString());
        Assert.False(root.GetProperty("previousTotalLoss").GetBoolean());
        Assert.Equal(1, host.History.Calls);
    }

    [Fact]
    public async Task WithoutScriptTheCheckRedrawsThePageWithItsAnswer()
    {
        using var host = new ToolsHost();
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync("History", token, script: false, ("registration", Registration));
        var html = WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains(VehicleHistoryCheckNarrative.Clean, html, StringComparison.Ordinal);
        Assert.Equal(1, host.History.Calls);
    }

    [Theory]
    [InlineData("History")]
    [InlineData("Value")]
    public async Task ANoScriptPaidAnswerRemainsVisibleWhenTheLookupHasNoEvidence(string handler)
    {
        using var host = new ToolsHost();
        var token = await host.TokenAsync();
        host.Lookup.Outcome = VehicleLookupOutcome.NotFound;
        using var answer = handler == "History"
            ? await host.PostAsync(handler, token, false, ("registration", Registration))
            : await host.PostAsync(handler, token, false, ("registration", Registration),
                ("source", "Brego"), ("mileage", "42000"), ("guideMonth-Brego", "2031-03"));
        var html = WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains(handler == "History" ? VehicleHistoryCheckNarrative.Clean : "2,450.00", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetValuationAnswersTheScriptWithTheFigureItsRowIsChosenBy()
    {
        using var host = new ToolsHost();
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync(
            "Value",
            token,
            script: true,
            ("registration", Registration),
            ("source", "Brego"),
            ("mileage", "42000"),
            ("guideMonth-Brego", "2031-03"));
        var root = await JsonAsync(answer);

        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal("2450.00", root.GetProperty("retail").GetString());
        Assert.Equal("1675.00", root.GetProperty("trade").GetString());
        Assert.Equal("2450.00", root.GetProperty("values").GetProperty("none").GetString());
        Assert.Equal("2205.00", root.GetProperty("values").GetProperty("10").GetString());
        Assert.Equal("1960.00", root.GetProperty("values").GetProperty("20").GetString());
        Assert.Equal("245.00", root.GetProperty("ptl").GetProperty("10").GetString());
        Assert.Equal("490.00", root.GetProperty("ptl").GetProperty("20").GetString());
        Assert.Equal("2031-03", root.GetProperty("guideMonth").GetString());
        Assert.Equal(42_000, host.Guide.Asked!.Mileage);
        Assert.Equal(1, host.Guide.Calls);
    }

    [Fact]
    public async Task WithoutScriptAValuationRedrawsThePageWithItsRowChosen()
    {
        using var host = new ToolsHost();
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync(
            "Value",
            token,
            script: false,
            ("registration", Registration),
            ("source", "Brego"),
            ("mileage", "42000"));
        var html = WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Contains("£2,450.00", html, StringComparison.Ordinal);
        Assert.Matches("data-tools-source=\"Brego\" class=\"selected\" aria-selected=\"true\"", html);
        Assert.Contains("from Brego retail", html, StringComparison.Ordinal);
        Assert.Contains("data-value-20=\"1960.00\"", html, StringComparison.Ordinal);
        Assert.Contains("data-ptl-20=\"490.00\"", html, StringComparison.Ordinal);
        Assert.Matches("name=\"mileage\"[\\s\\S]*?value=\"42000\"", html);
    }

    [Fact]
    public async Task ASourceThatCannotValueAnswersInTheCardsWords()
    {
        using var host = new ToolsHost();
        host.Guide.Refusal = GuideValuationNotValuedReason.NoVehicleData;
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync(
            "Value",
            token,
            script: true,
            ("registration", Registration),
            ("source", "Brego"),
            ("mileage", "42000"));
        var root = await JsonAsync(answer);

        Assert.Equal("not_valued", root.GetProperty("status").GetString());
        Assert.Equal(
            CaseWorkspaceLabels.Valuation.NotValued(ValuationSource.Brego, GuideValuationNotValuedReason.NoVehicleData),
            root.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("no-mileage", "Brego", "")]
    [InlineData("negative-mileage", "Brego", "-1")]
    [InlineData("not-a-guide", "EngineersValue", "42000")]
    public async Task AnAskThatCannotBeMadeIsRefused(string row, string source, string mileage)
    {
        _ = row;
        using var host = new ToolsHost();
        var token = await host.TokenAsync();

        using var answer = await host.PostAsync(
            "Value",
            token,
            script: true,
            ("registration", Registration),
            ("source", source),
            ("mileage", mileage));

        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        host.AssertNothingCharged();
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"(?<value>[^\"]+)\"")]
    private static partial Regex Token();

    private sealed class ToolsHost : IDisposable
    {
        private readonly IntakeWebApplicationFactory _root = IntakeWebApplicationFactory.WithoutDatabase();
        private readonly WebApplicationFactory<Program> _factory;

        public ToolsHost(string role = "User", bool connected = true)
        {
            _factory = _root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IVehicleLookupAdapter>();
                services.AddSingleton<IVehicleLookupAdapter>(Lookup);
                if (connected)
                {
                    services.AddSingleton<IVehicleHistoryCheckProvider>(History);
                    services.AddSingleton<IGuideValuationProvider>(Guide);
                }
            }));
            Client = IntakeWebDriver.CreateClient(_factory);
            Client.DefaultRequestHeaders.Add("X-Test-Roles", role);
        }

        public FakeLookup Lookup { get; } = new();

        public FakeHistory History { get; } = new();

        public FakeGuide Guide { get; } = new();

        public HttpClient Client { get; }

        public async Task<string> GetAsync(string path) =>
            WebUtility.HtmlDecode(await IntakeWebDriver.GetHtmlAsync(Client, path));

        public async Task<string> TokenAsync()
        {
            var match = Token().Match(await GetAsync(LookedUp));
            Assert.True(match.Success, "The looked-up page renders an antiforgery token.");
            return match.Groups["value"].Value;
        }

        public async Task<HttpResponseMessage> PostAsync(
            string handler,
            string token,
            bool script,
            params (string Name, string Value)[] fields)
        {
            var values = fields.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
            values["__RequestVerificationToken"] = token;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Tools?handler=" + handler)
            {
                Content = new FormUrlEncodedContent(values),
            };
            if (script)
            {
                request.Headers.Add("X-Requested-With", "fetch");
            }

            return await Client.SendAsync(request);
        }

        public void AssertNothingCharged()
        {
            Assert.Equal(0, History.Calls);
            Assert.Equal(0, Guide.Calls);
        }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private sealed class FakeLookup : IVehicleLookupAdapter
    {
        public int Calls { get; private set; }

        public VehicleLookupOutcome Outcome { get; set; } = VehicleLookupOutcome.Current;

        public Task<VehicleLookupResult> LookupAsync(VehicleLookupRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            var at = IntakeWebApplicationFactory.FixedUtcNow;
            var found = Outcome == VehicleLookupOutcome.Current;
            MotTestObservation[] tests = found
                ?
                [
                    new(new(2029, 3, 20), "PASSED", new(2030, 3, 19), 22_000, VehicleMileageUnit.Miles),
                    new(new(2030, 3, 20), "PASSED", new(2031, 3, 19), 30_000, VehicleMileageUnit.Miles),
                    new(new(2031, 3, 18), "PASSED", new(2032, 3, 17), 38_000, VehicleMileageUnit.Miles),
                ]
                : [];
            return Task.FromResult(new VehicleLookupResult(
                request.Registration,
                Outcome,
                "dvla-ves+dvsa-mot-history",
                "ves-1.2+mot-history-v1",
                "identity",
                at,
                at,
                found ? at : null,
                found ? new("Ford", "Transit", 2018, 1995, "Diesel") : null,
                tests,
                null));
        }
    }

    private sealed class FakeHistory : IVehicleHistoryCheckProvider
    {
        public int Calls { get; private set; }

        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(VehicleHistoryCheckResult.Found([]));
        }
    }

    private sealed class FakeGuide : IGuideValuationProvider
    {
        public int Calls { get; private set; }

        public GuideValuationRequest? Asked { get; private set; }

        public GuideValuationNotValuedReason? Refusal { get; set; }

        public ValuationSource Source => ValuationSource.Brego;

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Asked = request;
            return Refusal is { } reason
                ? throw new GuideValuationNotValuedException(Source, reason)
                : Task.FromResult(new GuideValuationQuote(2450m, 1675m, request.GuideMonth, request.Mileage));
        }
    }
}
