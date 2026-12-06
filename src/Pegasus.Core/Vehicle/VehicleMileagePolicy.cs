
namespace Pegasus.Core.Vehicle;

public sealed record VehicleMileageCalculation(
    long Value,
    VehicleMileageUnit Unit,
    DateOnly ObservedOn,
    string MethodKey,
    int MethodVersion,
    int SupportingObservationCount);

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
        observation is
        {
            Outcome: VehicleLookupOutcome.Current or VehicleLookupOutcome.Stale or VehicleLookupOutcome.Partial,
            MotTests.Count: 0,
            Mileage: null
        }
        && (observation.Failure is null || observation.Failure.Code == VehicleLookupFailure.DvsaNotFound
            || observation.Failure.Code.StartsWith("dvla_", StringComparison.Ordinal))
        && registration is not null
        && string.Equals(
            observation.Registration,
            new string(registration.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray()),
            StringComparison.Ordinal);

}
