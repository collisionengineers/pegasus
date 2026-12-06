using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Assessment;

/// <summary>
/// Whether a guide card was priced at the mileage its work holds now (D8: "if
/// the mileage changes the next action on the case should be advising it and
/// offering a re-lookup"): a card is tied to its ask by work, source, month
/// and figures, and one nothing ties is unknown, never current or out of date.
/// </summary>
public sealed class GuideValuationPricingTests
{
    private static readonly Guid Work = Guid.NewGuid();
    private static readonly DateOnly Month = new(2031, 5, 1);
    private static readonly DateTimeOffset First = new(2031, 5, 10, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ACardPricedAtTheMileageTheWorkHoldsIsCurrent()
    {
        var pricing = GuideValuationPricingPolicy.Of(
            Card(ValuationSource.Glasses, 17717m, 15600m), [Answer(ValuationSource.Glasses, 69000)], 69000, null);

        Assert.Equal(GuideCardPricedAt.SameMileage, pricing.State);
        Assert.Equal(69000, pricing.PricedMileage);
    }

    [Fact]
    public void ACardPricedAtAnotherMileageThanTheWorkHoldsNowIsOutOfDate()
    {
        var pricing = GuideValuationPricingPolicy.Of(
            Card(ValuationSource.Glasses, 17717m, 15600m), [Answer(ValuationSource.Glasses, 69000)], 71500, null);

        Assert.Equal(GuideCardPricedAt.OtherMileage, pricing.State);
        Assert.Equal(69000, pricing.PricedMileage);
        Assert.Equal("miles", pricing.PricedUnit);
    }

    /// <summary>The ask is made in whole miles, so a unit change that is the same distance changes nothing.</summary>
    [Theory]
    [InlineData(111_044, "kilometres", 69000, "miles", GuideCardPricedAt.SameMileage)]
    [InlineData(69000, null, 111_044, "km", GuideCardPricedAt.SameMileage)]
    [InlineData(69000, "miles", 69000, "kilometres", GuideCardPricedAt.OtherMileage)]
    public void MileagesAreComparedInWholeMiles(
        long pricedMileage, string? pricedUnit, long workMileage, string? workUnit, GuideCardPricedAt expected)
    {
        var pricing = GuideValuationPricingPolicy.Of(
            Card(ValuationSource.Glasses, 17717m, 15600m),
            [Answer(ValuationSource.Glasses, pricedMileage, pricedUnit ?? string.Empty)],
            workMileage,
            workUnit);

        Assert.Equal(expected, pricing.State);
    }

    /// <summary>A card nothing ties to an ask is unknown: it is not assumed current, and it is not flagged.</summary>
    [Theory]
    [InlineData("edited figures")]
    [InlineData("another source")]
    [InlineData("another month")]
    [InlineData("no answers")]
    [InlineData("answer kept no figures")]
    [InlineData("no mileage held")]
    [InlineData("unit that cannot be read")]
    [InlineData("a card with a blank box")]
    public void ACardNothingTiesToAnAskIsUnknown(string scenario)
    {
        var card = scenario switch
        {
            "edited figures" => Card(ValuationSource.Glasses, 17700m, 15600m),
            "a card with a blank box" => Card(ValuationSource.Glasses, 17717m, null),
            _ => Card(ValuationSource.Glasses, 17717m, 15600m),
        };
        IReadOnlyList<GuideValuationAnswer> answers = scenario switch
        {
            "another source" => [Answer(ValuationSource.Brego, 69000)],
            "another month" => [Answer(ValuationSource.Glasses, 69000) with { GuideMonth = Month.AddMonths(-1) }],
            "no answers" => [],
            "answer kept no figures" =>
                [Answer(ValuationSource.Glasses, 69000) with { WorkId = null, RetailValue = null, TradeValue = null }],
            "unit that cannot be read" => [Answer(ValuationSource.Glasses, 69000, "furlongs")],
            _ => [Answer(ValuationSource.Glasses, 69000)],
        };

        var pricing = GuideValuationPricingPolicy.Of(card, answers, scenario == "no mileage held" ? null : 71500, null);

        Assert.Equal(GuideCardPricedAt.Unknown, pricing.State);
    }

    /// <summary>The ask that gave the card's figures is the latest one that did, so a figure asked twice is the later ask.</summary>
    [Fact]
    public void TheLatestAskThatGaveTheCardsFiguresPricedIt()
    {
        var pricing = GuideValuationPricingPolicy.Of(
            Card(ValuationSource.Glasses, 17717m, 15600m),
            [
                Answer(ValuationSource.Glasses, 69000),
                Answer(ValuationSource.Glasses, 71500) with { AnsweredAtUtc = First.AddDays(3) },
                Answer(ValuationSource.Glasses, 80000) with { AnsweredAtUtc = First.AddDays(1), RetailValue = 17000m },
            ],
            71500,
            null);

        Assert.Equal(GuideCardPricedAt.SameMileage, pricing.State);
        Assert.Equal(71500, pricing.PricedMileage);
    }

    /// <summary>
    /// Only the latest card of a source is read, as the Case shows it, and an
    /// older month's card or a card of Engineer's Value is no business of it.
    /// </summary>
    [Fact]
    public void OnlyTheLatestCardOfEachGuideSourceIsAdvisedOn()
    {
        var older = Card(ValuationSource.Glasses, 18000m, 16000m, date: new DateOnly(2031, 4, 2), month: Month.AddMonths(-1));
        var latest = Card(ValuationSource.Glasses, 17717m, 15600m);
        var brego = Card(ValuationSource.Brego, 17717m, 15600m);
        var engineers = Card(ValuationSource.EngineersValue, 17717m, 15600m);
        GuideValuationAnswer[] answers =
        [
            Answer(ValuationSource.Glasses, 69000),
            Answer(ValuationSource.Glasses, 60000) with { RetailValue = 18000m, TradeValue = 16000m, GuideMonth = Month.AddMonths(-1) },
            Answer(ValuationSource.Brego, 71500),
        ];

        var sources = GuideValuationPricingPolicy.ToAskAgain([older, latest, brego, engineers], answers, 71500, null);

        Assert.Equal([ValuationSource.Glasses], sources);
    }

    [Fact]
    public void NoCardOutOfDateAdvisesNothing()
    {
        Assert.Empty(GuideValuationPricingPolicy.ToAskAgain([], [], 71500, null));
        Assert.Empty(GuideValuationPricingPolicy.ToAskAgain(
            [Card(ValuationSource.Glasses, 17717m, 15600m)], [Answer(ValuationSource.Glasses, 69000)], 69000, null));
    }

    private static CaseValuation Card(
        ValuationSource source,
        decimal? retail,
        decimal? trade,
        DateOnly? date = null,
        DateOnly? month = null) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new ValuationDetails(source, date ?? new DateOnly(2031, 5, 10), new TimeOnly(9, 0), null, retail, trade, month ?? Month),
            "test",
            First);

    private static GuideValuationAnswer Answer(ValuationSource source, long mileage, string unit = "miles") => new(
        Work, source, Month, "KY12CAB", mileage, unit, 17717m, 15600m, First);
}
