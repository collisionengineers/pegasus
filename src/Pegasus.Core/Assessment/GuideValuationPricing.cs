using Pegasus.Core.Cases;

namespace Pegasus.Core.Assessment;

/// <summary>What is known of the mileage a guide card was priced at, against the work's mileage now.</summary>
public enum GuideCardPricedAt
{
    /// <summary>
    /// Not known, and so neither current nor out of date: no answered ask of
    /// the work gave exactly this card's figures (a card typed by hand or
    /// edited after its fetch, a card another work copied, a card from before
    /// the ledger kept the work and the figures), or the work holds no mileage,
    /// or a mileage unit that cannot be read.
    /// </summary>
    Unknown,

    /// <summary>The ask that answered this card's figures was made at the work's mileage now.</summary>
    SameMileage,

    /// <summary>The ask that answered this card's figures was made at another mileage than the work's now.</summary>
    OtherMileage,
}

/// <summary>
/// One guide card's pricing: what is known (<see cref="State"/>) and, when an
/// ask is tied to the card, the mileage and unit it was asked at.
/// </summary>
public sealed record GuideCardPricing(
    ValuationSource Source,
    GuideCardPricedAt State,
    long? PricedMileage = null,
    string? PricedUnit = null);

/// <summary>
/// Whether a guide card was priced at the mileage its work holds now (D8: "if
/// the mileage changes the next action on the case should be advising it and
/// offering a re-lookup"). A card is tied to the ask that priced it by its
/// work, source, guide month and figures: the latest answered ask of the work
/// that gave exactly those figures. A card nothing ties is
/// <see cref="GuideCardPricedAt.Unknown"/>, never assumed current or out of
/// date. Mileages are compared in whole miles, as a provider is asked for them.
/// </summary>
public static class GuideValuationPricingPolicy
{
    /// <param name="card">A guide card of the work.</param>
    /// <param name="answers">The work's answered asks (<see cref="IGuideValuationFetchLedger.AnswersAsync"/>).</param>
    /// <param name="workMileage">The work's accepted mileage; null when it holds none.</param>
    /// <param name="workUnit">The unit of <paramref name="workMileage"/>; null reads as miles.</param>
    public static GuideCardPricing Of(
        CaseValuation card,
        IReadOnlyCollection<GuideValuationAnswer> answers,
        long? workMileage,
        string? workUnit)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(answers);
        var details = card.Details;
        if (!ValuationSources.IsGuide(details.Source)
            || details.GuideMonth is not { } month
            || details.RetailValue is not { } retail
            || details.TradeValue is not { } trade)
        {
            return new(details.Source, GuideCardPricedAt.Unknown);
        }

        var answer = answers
            .Where(item => item.Source == details.Source
                && item.GuideMonth == new DateOnly(month.Year, month.Month, 1)
                && item.RetailValue == retail
                && item.TradeValue == trade)
            .OrderByDescending(item => item.AnsweredAtUtc)
            .FirstOrDefault();
        if (answer is null)
        {
            return new(details.Source, GuideCardPricedAt.Unknown);
        }

        if (workMileage is not { } current
            || !CaseOdometer.TryWholeMiles(answer.Mileage, answer.MileageUnit, out var pricedMiles)
            || !CaseOdometer.TryWholeMiles(current, workUnit, out var currentMiles))
        {
            return new(details.Source, GuideCardPricedAt.Unknown, answer.Mileage, answer.MileageUnit);
        }

        return new(
            details.Source,
            pricedMiles == currentMiles ? GuideCardPricedAt.SameMileage : GuideCardPricedAt.OtherMileage,
            answer.Mileage,
            answer.MileageUnit);
    }

    /// <summary>
    /// The pricing of the latest card of each guide source the work holds, the
    /// card the Case shows for the source, in the order of the sources.
    /// </summary>
    public static IReadOnlyList<GuideCardPricing> OfLatestCards(
        IReadOnlyList<CaseValuation> cards,
        IReadOnlyCollection<GuideValuationAnswer> answers,
        long? workMileage,
        string? workUnit)
    {
        ArgumentNullException.ThrowIfNull(cards);
        return
        [
            .. cards
                .Where(card => ValuationSources.IsGuide(card.Details.Source))
                .GroupBy(card => card.Details.Source)
                .OrderBy(group => group.Key)
                .Select(group => group
                    .OrderByDescending(card => card.Details.Date)
                    .ThenByDescending(card => card.Details.Time)
                    .ThenByDescending(card => card.RecordedAtUtc)
                    .First())
                .Select(card => Of(card, answers, workMileage, workUnit)),
        ];
    }

    /// <summary>
    /// The sources whose latest card was priced at another mileage than the
    /// work's now: the cards the Case's Next action can advise asking again
    /// for. A card of unknown pricing is not one.
    /// </summary>
    public static IReadOnlyList<ValuationSource> ToAskAgain(
        IReadOnlyList<CaseValuation> cards,
        IReadOnlyCollection<GuideValuationAnswer> answers,
        long? workMileage,
        string? workUnit) =>
        [
            .. OfLatestCards(cards, answers, workMileage, workUnit)
                .Where(pricing => pricing.State == GuideCardPricedAt.OtherMileage)
                .Select(pricing => pricing.Source),
        ];
}

/// <summary>
/// Reads the guide sources of one work whose card was priced at another
/// mileage than the work's now. It writes nothing and asks no provider.
/// </summary>
public sealed class ListValuationsToAskAgain(
    IListCaseValuations valuations,
    ICaseDataQueries caseData,
    IGuideValuationFetchLedger ledger)
{
    private readonly IListCaseValuations _valuations =
        valuations ?? throw new ArgumentNullException(nameof(valuations));
    private readonly ICaseDataQueries _caseData = caseData ?? throw new ArgumentNullException(nameof(caseData));
    private readonly IGuideValuationFetchLedger _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));

    public async Task<IReadOnlyList<ValuationSource>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        var cards = await _valuations.ExecuteAsync(caseId, work, cancellationToken);
        if (!cards.Any(card => ValuationSources.IsGuide(card.Details.Source)))
        {
            return [];
        }

        var data = await _caseData.GetAsync(caseId, work, cancellationToken);
        if (data is null)
        {
            return [];
        }

        var answers = await _ledger.AnswersAsync(caseId, work, cancellationToken);
        return GuideValuationPricingPolicy.ToAskAgain(
            cards, answers, FetchGuideValuation.AcceptedMileage(data), FetchGuideValuation.AcceptedMileageUnit(data));
    }
}
