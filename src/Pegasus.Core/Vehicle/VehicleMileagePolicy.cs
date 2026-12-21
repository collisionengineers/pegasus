
namespace Pegasus.Core.Vehicle;

public sealed record VehicleMileageCalculation(
    long Value,
    VehicleMileageUnit Unit,
    DateOnly ObservedOn,
    string MethodKey,
    int MethodVersion,
    int SupportingObservationCount);

/// <summary>
/// The bounds the MOT readings leave open when they disagree: a miles figure for
/// each end, absent only if the stored estimate lacks it.
/// </summary>
public sealed record VehicleMileageDisagreement(long? Low, long? High);

/// <summary>Pegasus-specific vehicle lookup display policy.</summary>
public static class VehicleMileagePolicy
{
    /// <summary>
    /// The lookup answered for the Case's current registration and DVSA holds no
    /// MOT test, so there is no odometer reading to give (operator, 9 October
    /// 2026: a vehicle before its first MOT). DVSA answers that either as an
    /// empty history or as its "no MOT" not-found beside the DVLA record.
    /// </summary>
    public static bool HasNoMotHistory(VehicleLookupObservation? observation, string? registration) =>
        observation is not null
        && NoMotHistory(observation.Outcome, observation.MotTests.Count, observation.Mileage, observation.Failure)
        && IsFor(observation, registration);

    /// <summary>The same, for an answer just given, with no Case to hold it.</summary>
    public static bool HasNoMotHistory(VehicleLookupProcessedOutcome answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return NoMotHistory(answer.Result.Outcome, answer.Result.MotTests.Count, answer.Mileage, answer.Result.Failure);
    }

    /// <summary>
    /// The lookup answered for the Case's current registration and made no
    /// estimate because the newest usable MOT reading is more than 18 months
    /// old: the package's own reason, stored with the estimate (operator, 7
    /// December 2026: "No recent MOT", only for that case). Every other reason
    /// the history gives no estimate is not this.
    /// </summary>
    public static bool HasNoRecentMot(VehicleLookupObservation? observation, string? registration) =>
        observation is not null
        && NoRecentMot(observation.Outcome, observation.EstimateNoFillReason)
        && IsFor(observation, registration);

    /// <summary>The same, for an answer just given, with no Case to hold it.</summary>
    public static bool HasNoRecentMot(VehicleLookupProcessedOutcome answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return NoRecentMot(answer.Result.Outcome, MotMileagePackage.NoFillReason(answer.Estimate));
    }

    /// <summary>
    /// The lookup answered for the Case's current registration and its MOT
    /// readings disagree, so it filled no figure and gave a range instead
    /// (operator, 16 December 2026): a latest reading that rose too fast, or a
    /// later reading that dropped. Any other range, abstention or withheld
    /// estimate is not this, and neither is a range stored with no reason.
    /// </summary>
    public static VehicleMileageDisagreement? MotReadingsDisagree(VehicleLookupObservation? observation, string? registration) =>
        observation is not null && IsFor(observation, registration)
            ? Disagreement(observation.Outcome, observation.Estimate)
            : null;

    /// <summary>The same, for an answer just given, with no Case to hold it.</summary>
    public static VehicleMileageDisagreement? MotReadingsDisagree(VehicleLookupProcessedOutcome answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return Disagreement(answer.Result.Outcome, answer.Estimate);
    }

    private static bool Answered(VehicleLookupOutcome outcome) =>
        outcome is VehicleLookupOutcome.Current or VehicleLookupOutcome.Stale or VehicleLookupOutcome.Partial;

    private static bool NoMotHistory(
        VehicleLookupOutcome outcome,
        int motTests,
        VehicleMileageCalculation? mileage,
        VehicleLookupFailure? failure) =>
        Answered(outcome)
        && motTests == 0
        && mileage is null
        && (failure is null || failure.Code == VehicleLookupFailure.DvsaNotFound
            || failure.Code.StartsWith("dvla_", StringComparison.Ordinal));

    private static bool NoRecentMot(
        VehicleLookupOutcome outcome,
        CollisionEngineers.MotMileage.MotMileageNoFillReason? reason) =>
        Answered(outcome)
        && reason == CollisionEngineers.MotMileage.MotMileageNoFillReason.ReadingOlderThanLimit;

    private static VehicleMileageDisagreement? Disagreement(
        VehicleLookupOutcome outcome,
        CollisionEngineers.MotMileage.MotMileageEstimate? estimate) =>
        Answered(outcome)
        && estimate is
        {
            Kind: CollisionEngineers.MotMileage.MotMileageEstimateKind.QualifiedRange,
            RangeReason: CollisionEngineers.MotMileage.MotMileageRangeReason.LatestRise
                or CollisionEngineers.MotMileage.MotMileageRangeReason.UnconfirmedDrop
        }
            ? new VehicleMileageDisagreement(estimate.Low, estimate.High)
            : null;

    private static bool IsFor(VehicleLookupObservation observation, string? registration) =>
        registration is not null
        && string.Equals(
            observation.Registration,
            new string(registration.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray()),
            StringComparison.Ordinal);
}
