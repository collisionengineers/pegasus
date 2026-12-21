using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

/// <summary>The Tools page's asks about a registration with no Case.</summary>
public sealed class VehicleToolsTests
{
    private const string Registration = "AB12CDE";

    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    // Late on 31 December UTC in a winter month, so London and UTC agree.
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ATypedRegistrationIsAskedWithoutItsSpacing()
    {
        var lookup = new StubLookup(Described);

        var answer = await Tools(lookup).LookUpAsync(Staff, " ab12 cde ", default);

        Assert.Equal(Registration, lookup.Asked);
        Assert.Equal(VehicleLookupOutcome.Current, Assert.IsType<VehicleLookupProcessedOutcome>(answer).Result.Outcome);
    }

    [Theory]
    [InlineData("nothing", null)]
    [InlineData("punctuation", " - ")]
    [InlineData("too-long", "ABCDEFGHIJKLMNOPQRSTU")]
    public async Task WhatIsNotARegistrationAsksNobody(string row, string? typed)
    {
        _ = row;
        var lookup = new StubLookup(Described);

        Assert.Null(await Tools(lookup).LookUpAsync(Staff, typed, default));
        Assert.Null(lookup.Asked);
    }

    [Fact]
    public async Task AnAnswerCarriesTheMotMileageEstimate()
    {
        var answer = await Tools(new StubLookup(Described)).LookUpAsync(Staff, Registration, default);

        var estimate = Assert.IsType<VehicleLookupProcessedOutcome>(answer).Estimate;
        Assert.NotNull(estimate);
        Assert.NotNull(MotMileagePackage.FillMiles(estimate));
    }

    [Fact]
    public async Task ANotFoundAnswerHasNoEvidenceAndNoEstimate()
    {
        var lookup = new StubLookup(request => Result(request, VehicleLookupOutcome.NotFound, null, [], null));

        var answer = await Tools(lookup).LookUpAsync(Staff, Registration, default);

        var found = Assert.IsType<VehicleLookupProcessedOutcome>(answer);
        Assert.False(found.Result.HasEvidence);
        Assert.Null(found.Estimate);
    }

    [Fact]
    public async Task AHistoryCheckReadsAsTheCaseWouldRecordIt()
    {
        var history = new StubHistory(() => VehicleHistoryCheckResult.Found([]));

        var checkedHistory = await Tools(history: history).CheckHistoryAsync(Staff, Registration, default);

        Assert.Equal(VehicleToolsHistoryOutcome.Checked, checkedHistory.Outcome);
        Assert.Equal(VehicleHistoryCheckNarrative.Clean, checkedHistory.Text);
    }

    [Fact]
    public async Task AVehicleExperianDoesNotHoldHasNoWording()
    {
        var history = new StubHistory(() => VehicleHistoryCheckResult.NotFound);

        var checkedHistory = await Tools(history: history).CheckHistoryAsync(Staff, Registration, default);

        Assert.Equal(VehicleToolsHistoryOutcome.NoVehicleData, checkedHistory.Outcome);
        Assert.Null(checkedHistory.Text);
    }

    [Fact]
    public async Task AWriteOffOnRecordIsSaidSoThePageCanPreselect()
    {
        var found = new StubHistory(() => VehicleHistoryCheckResult.Found([new("N", null, null)]));
        var clean = new StubHistory(() => VehicleHistoryCheckResult.Found([]));

        Assert.True((await Tools(history: found).CheckHistoryAsync(Staff, Registration, default)).WriteOffFound);
        Assert.False((await Tools(history: clean).CheckHistoryAsync(Staff, Registration, default)).WriteOffFound);
    }

    [Fact]
    public void TheEngineerValuesAreTheCaseCalculationForEachPreviousTotalLoss()
    {
        var values = VehicleTools.EngineerValues(2450m);

        Assert.Equal([2450m, 2205m, 1960m], values.Select(calculation => calculation.Proposal));
        Assert.Equal([0m, 245m, 490m], values.Select(calculation => calculation.PriorTotalLossAmount));
        foreach (var calculation in values)
        {
            var asTheCase = ValuationCalculationPolicy.Calculate(
                new(2450m, false, false, calculation.PriorTotalLossPercentage, [], 0m));
            Assert.Equal(asTheCase.Proposal, calculation.Proposal);
        }
    }

    [Theory]
    [InlineData("glasses", ValuationSource.Glasses, false)]
    [InlineData("brego", ValuationSource.Brego, false)]
    [InlineData("cazana", ValuationSource.Cazana, true)]
    [InlineData("cap", ValuationSource.Cap, true)]
    public void CazanaAndCapAreThePaidGuides(string row, ValuationSource source, bool paid)
    {
        _ = row;
        Assert.Equal(paid, VehicleTools.IsPaid(source));
    }

    [Fact]
    public async Task AFailedOrMissingHistoryProviderIsUnavailable()
    {
        var failing = new StubHistory(() => throw new VehicleHistoryCheckUnavailableException());

        var failed = await Tools(history: failing).CheckHistoryAsync(Staff, Registration, default);
        var unconnected = Tools();

        Assert.Equal(VehicleToolsHistoryOutcome.Unavailable, failed.Outcome);
        Assert.False(unconnected.IsHistoryConnected);
        Assert.Equal(
            VehicleToolsHistoryOutcome.Unavailable,
            (await unconnected.CheckHistoryAsync(Staff, Registration, default)).Outcome);
    }

    [Fact]
    public async Task AValuationAsksTheSourceAtTheGivenMilesAndMonthWithNoCase()
    {
        var guide = new StubGuide(ValuationSource.Brego, Quoted);

        var valuation = await Tools(guide: guide).ValueAsync(
            Staff, ValuationSource.Brego, "ab12 cde", 42_000, new DateOnly(2026, 10, 17), default);

        Assert.Equal(VehicleToolsValuationOutcome.Valued, valuation.Outcome);
        Assert.Equal(2450m, valuation.Quote!.RetailValue);
        var asked = Assert.IsType<GuideValuationRequest>(guide.Asked);
        Assert.Equal(Guid.Empty, asked.CaseId);
        Assert.Equal(Registration, asked.Registration);
        Assert.Equal(42_000, asked.Mileage);
        Assert.Equal("Miles", asked.MileageUnit);
        Assert.Equal(new DateOnly(2026, 10, 1), asked.GuideMonth);
    }

    [Theory]
    [InlineData("no-month", ValuationSource.Glasses, null)]
    [InlineData("today-only", ValuationSource.Cap, "2026-10-01")]
    public async Task TheCurrentMonthIsAskedWithoutAChoice(string row, ValuationSource source, string? chosen)
    {
        _ = row;
        var guide = new StubGuide(source, Quoted);

        await Tools(guide: guide).ValueAsync(
            Staff,
            source,
            Registration,
            42_000,
            chosen is null ? null : DateOnly.Parse(chosen, System.Globalization.CultureInfo.InvariantCulture),
            default);

        Assert.Equal(new DateOnly(2026, 12, 1), guide.Asked!.GuideMonth);
    }

    [Fact]
    public async Task ASourceThatCannotValueTheVehicleSaysWhy()
    {
        var guide = new StubGuide(
            ValuationSource.Cap,
            _ => throw new GuideValuationNotValuedException(ValuationSource.Cap, GuideValuationNotValuedReason.MileageTooHigh));

        var valuation = await Tools(guide: guide).ValueAsync(Staff, ValuationSource.Cap, Registration, 1, null, default);

        Assert.Equal(VehicleToolsValuationOutcome.NotValued, valuation.Outcome);
        Assert.Equal(GuideValuationNotValuedReason.MileageTooHigh, valuation.Reason);
    }

    [Fact]
    public async Task AFailedOrMissingGuideProviderIsUnavailable()
    {
        var failing = new StubGuide(
            ValuationSource.Cazana,
            _ => throw new GuideValuationProviderUnavailableException(ValuationSource.Cazana));
        var tools = Tools(guide: failing);

        var failed = await tools.ValueAsync(Staff, ValuationSource.Cazana, Registration, 1, null, default);
        var unconnected = await tools.ValueAsync(Staff, ValuationSource.Brego, Registration, 1, null, default);

        Assert.Equal(VehicleToolsValuationOutcome.Unavailable, failed.Outcome);
        Assert.False(tools.IsConnected(ValuationSource.Brego));
        Assert.Equal(VehicleToolsValuationOutcome.Unavailable, unconnected.Outcome);
    }

    [Fact]
    public async Task OnlyStaffWithCaseworkMayAsk()
    {
        var lookup = new StubLookup(Described);
        var history = new StubHistory(() => VehicleHistoryCheckResult.Found([]));
        var guide = new StubGuide(ValuationSource.Brego, Quoted);
        var tools = Tools(lookup, history, guide);
        var other = ActionActor.SystemWorker("tools-test");

        await Assert.ThrowsAsync<StaffAuthorizationException>(() => tools.LookUpAsync(other, Registration, default));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() => tools.CheckHistoryAsync(other, Registration, default));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => tools.ValueAsync(other, ValuationSource.Brego, Registration, 1, null, default));
        Assert.Null(lookup.Asked);
        Assert.Equal(0, history.Calls);
        Assert.Null(guide.Asked);
    }

    private static VehicleTools Tools(
        StubLookup? lookup = null,
        StubHistory? history = null,
        StubGuide? guide = null) => new(
            lookup ?? new StubLookup(Described),
            history is null ? [] : new IVehicleHistoryCheckProvider[] { history },
            guide is null ? [] : new IGuideValuationProvider[] { guide },
            new FixedTime(Now));

    private static VehicleLookupResult Described(VehicleLookupRequest request) => Result(
        request,
        VehicleLookupOutcome.Current,
        new("Ford", "Transit", 2018, 1995, "Diesel"),
        [
            new(new(2024, 3, 20), "PASSED", new(2025, 3, 19), 22_000, VehicleMileageUnit.Miles),
            new(new(2025, 3, 20), "PASSED", new(2026, 3, 19), 30_000, VehicleMileageUnit.Miles),
            new(new(2026, 3, 18), "PASSED", new(2027, 3, 17), 38_000, VehicleMileageUnit.Miles),
        ],
        null);

    private static VehicleLookupResult Result(
        VehicleLookupRequest request,
        VehicleLookupOutcome outcome,
        VehicleDetails? vehicle,
        IReadOnlyList<MotTestObservation> tests,
        VehicleLookupFailure? failure) => new(
            request.Registration,
            outcome,
            "dvla-ves+dvsa-mot-history",
            "ves-1.2+mot-history-v1",
            "identity",
            Now,
            Now,
            vehicle is null && tests.Count == 0 ? null : Now,
            vehicle,
            tests,
            failure);

    private static GuideValuationQuote Quoted(GuideValuationRequest request) =>
        new(2450m, 1675m, request.GuideMonth, request.Mileage);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubLookup(Func<VehicleLookupRequest, VehicleLookupResult> answer) : IVehicleLookupAdapter
    {
        public string? Asked { get; private set; }

        public Task<VehicleLookupResult> LookupAsync(VehicleLookupRequest request, CancellationToken cancellationToken)
        {
            Asked = request.Registration;
            return Task.FromResult(answer(request));
        }
    }

    private sealed class StubHistory(Func<VehicleHistoryCheckResult> answer) : IVehicleHistoryCheckProvider
    {
        public int Calls { get; private set; }

        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    private sealed class StubGuide(
        ValuationSource source,
        Func<GuideValuationRequest, GuideValuationQuote> answer) : IGuideValuationProvider
    {
        public ValuationSource Source => source;

        public GuideValuationRequest? Asked { get; private set; }

        public Task<GuideValuationQuote> GetAsync(GuideValuationRequest request, CancellationToken cancellationToken)
        {
            Asked = request;
            return Task.FromResult(answer(request));
        }
    }
}
