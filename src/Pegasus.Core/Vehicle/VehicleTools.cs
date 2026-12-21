using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.Vehicle;

/// <summary>What one Experian check asked from the Tools page came back with.</summary>
public enum VehicleToolsHistoryOutcome
{
    /// <summary>The check answered; the wording is the Case's history wording.</summary>
    Checked,

    /// <summary>Experian holds no vehicle for the registration.</summary>
    NoVehicleData,

    /// <summary>No provider is connected, or the connected one failed.</summary>
    Unavailable,
}

/// <summary><see cref="WriteOffFound"/> preselects the page's previous total loss, as on a Case.</summary>
public sealed record VehicleToolsHistory(
    VehicleToolsHistoryOutcome Outcome,
    string? Text = null,
    bool WriteOffFound = false);

/// <summary>What one Get valuation asked from the Tools page came back with.</summary>
public enum VehicleToolsValuationOutcome
{
    Valued,

    /// <summary>The source answered that it cannot value the vehicle.</summary>
    NotValued,

    /// <summary>No provider is connected for the source, or the connected one failed.</summary>
    Unavailable,
}

public sealed record VehicleToolsValuation(
    ValuationSource Source,
    VehicleToolsValuationOutcome Outcome,
    GuideValuationQuote? Quote = null,
    GuideValuationNotValuedReason? Reason = null);

/// <summary>
/// The Tools page's asks about a registration that has no Case: the DVLA and
/// DVSA lookup, the Experian check and a guide valuation. Nothing is recorded:
/// no Case, work item, card or fetch ledger entry, so asking again asks, and
/// is charged for, again.
/// </summary>
public sealed class VehicleTools(
    IVehicleLookupAdapter lookupAdapter,
    IEnumerable<IVehicleHistoryCheckProvider> historyProviders,
    IEnumerable<IGuideValuationProvider> guideProviders,
    TimeProvider timeProvider)
{
    private readonly IVehicleLookupAdapter _lookupAdapter =
        lookupAdapter ?? throw new ArgumentNullException(nameof(lookupAdapter));
    private readonly IVehicleHistoryCheckProvider? _historyProvider =
        (historyProviders ?? throw new ArgumentNullException(nameof(historyProviders))).SingleOrDefault();
    private readonly IReadOnlyList<IGuideValuationProvider> _guideProviders =
        (guideProviders ?? throw new ArgumentNullException(nameof(guideProviders))).ToArray();
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <summary>The guides the page offers, in the order it lists them.</summary>
    public static IReadOnlyList<ValuationSource> GuideSources { get; } =
    [
        ValuationSource.Glasses,
        ValuationSource.Brego,
        ValuationSource.Cazana,
        ValuationSource.Cap,
    ];

    /// <summary>Whether a lookup from the guide is paid for; the operator's list, not a derived fact.</summary>
    public static bool IsPaid(ValuationSource source) => source is ValuationSource.Cazana or ValuationSource.Cap;

    /// <summary>
    /// The Case's calculation on a guide retail alone, with no previous total
    /// loss and then with each of its percentages, in that order.
    /// </summary>
    public static IReadOnlyList<ValuationCalculation> EngineerValues(decimal retail) =>
    [
        EngineerValue(retail, null),
        .. ValuationCalculationPolicy.PriorTotalLossPercentages.Select(percentage => EngineerValue(retail, percentage)),
    ];

    public bool IsHistoryConnected => _historyProvider is not null;

    public bool IsConnected(ValuationSource source) =>
        _guideProviders.Any(candidate => candidate.Source == source);

    /// <summary>The month a valuation is asked in when none is chosen: the current London month.</summary>
    public DateOnly CurrentGuideMonth()
    {
        var today = LondonCalendar.DateAt(_timeProvider.GetUtcNow());
        return new(today.Year, today.Month, 1);
    }

    /// <summary>
    /// The typed registration as a lookup request: separators removed and
    /// upper-cased. Null when what is left is not a registration.
    /// </summary>
    public static VehicleLookupRequest? Registration(string? typed)
    {
        var normalized = ImageIntakeLifecycleRules.NormalizeRegistrationInput(typed);
        return normalized.Length is 0 or > 20 ? null : new(normalized);
    }

    /// <summary>DVLA and DVSA for the typed registration; null when it is not a registration.</summary>
    public async Task<VehicleLookupProcessedOutcome?> LookUpAsync(
        ActionActor actor,
        string? typed,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (Registration(typed) is not { } request)
        {
            return null;
        }

        var result = await _lookupAdapter.LookupAsync(request, cancellationToken);
        ArgumentNullException.ThrowIfNull(result);
        result.EnsureValidFor(request);
        return VehicleLookupProcessedOutcome.Derive(result);
    }

    /// <summary>One press of Run Experian check.</summary>
    public async Task<VehicleToolsHistory> CheckHistoryAsync(
        ActionActor actor,
        string registration,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var request = Registration(registration)
            ?? throw new ArgumentException("A vehicle registration is required.", nameof(registration));
        if (_historyProvider is null)
        {
            return new(VehicleToolsHistoryOutcome.Unavailable);
        }

        VehicleHistoryCheckResult result;
        try
        {
            result = await _historyProvider.CheckAsync(request.Registration, cancellationToken);
        }
        catch (VehicleHistoryCheckUnavailableException)
        {
            return new(VehicleToolsHistoryOutcome.Unavailable);
        }

        ArgumentNullException.ThrowIfNull(result);
        return result.VehicleFound
            ? new(
                VehicleToolsHistoryOutcome.Checked,
                VehicleHistoryCheckNarrative.Compose(result),
                result.WriteOffs.Count > 0)
            : new(VehicleToolsHistoryOutcome.NoVehicleData);
    }

    /// <summary>
    /// One press of Get valuation. A guide valued only as it stands today is
    /// asked for the current month whatever month is given.
    /// </summary>
    public async Task<VehicleToolsValuation> ValueAsync(
        ActionActor actor,
        ValuationSource source,
        string registration,
        long miles,
        DateOnly? guideMonth,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (!GuideSources.Contains(source))
        {
            throw new ArgumentOutOfRangeException(nameof(source), "The valuation source has no guide to fetch.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(miles);
        var request = Registration(registration)
            ?? throw new ArgumentException("A vehicle registration is required.", nameof(registration));
        var provider = _guideProviders.FirstOrDefault(candidate => candidate.Source == source);
        if (provider is null)
        {
            return new(source, VehicleToolsValuationOutcome.Unavailable);
        }

        var month = guideMonth is { } chosen && !ValuationSources.IsValuedTodayOnly(source)
            ? new DateOnly(chosen.Year, chosen.Month, 1)
            : CurrentGuideMonth();
        try
        {
            // No Case stands behind the ask; a provider only logs the identifier.
            var quote = await provider.GetAsync(
                new(actor, Guid.Empty, request.Registration, miles, nameof(VehicleMileageUnit.Miles), month),
                cancellationToken);
            ArgumentNullException.ThrowIfNull(quote);
            return new(source, VehicleToolsValuationOutcome.Valued, quote);
        }
        catch (GuideValuationProviderUnavailableException)
        {
            return new(source, VehicleToolsValuationOutcome.Unavailable);
        }
        catch (GuideValuationNotValuedException notValued)
        {
            return new(source, VehicleToolsValuationOutcome.NotValued, Reason: notValued.Reason);
        }
    }

    private static ValuationCalculation EngineerValue(decimal retail, decimal? percentage) =>
        ValuationCalculationPolicy.Calculate(new(retail, false, false, percentage, [], 0m));
}
