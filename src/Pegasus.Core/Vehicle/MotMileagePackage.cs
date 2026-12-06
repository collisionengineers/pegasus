using CollisionEngineers.MotMileage;
using PackageObservation = CollisionEngineers.VehicleLookup.MotTestObservation;
using PackageUnit = CollisionEngineers.VehicleLookup.VehicleMileageUnit;
using PackagePolicy = CollisionEngineers.MotMileage.VehicleMileagePolicy;

namespace Pegasus.Core.Vehicle;

/// <summary>Maps Pegasus lookup observations to the shared mileage policy.</summary>
public static class MotMileagePackage
{
    // Operator: "Wider than 100,000 miles".
    public const long WidestRangeMiles = 100_000;

    private static PackageObservation[] Observations(IReadOnlyList<MotTestObservation> observations) =>
        [.. observations.Select(item => new PackageObservation(item.TestDate, item.TestStatus)
        {
            ExpiryDate = item.ExpiryDate,
            Mileage = item.Mileage,
            MileageUnit = item.MileageUnit is { } unit ? ToPackage(unit) : null,
            CompletedAtUtc = item.CompletedAtUtc,
            OdometerResultType = item.OdometerResultType
        })];

    // The two unit enums are mapped by name, never by number: a reordered
    // member must not turn miles into kilometres.
    internal static PackageUnit ToPackage(VehicleMileageUnit unit) => unit switch
    {
        VehicleMileageUnit.Miles => PackageUnit.Miles,
        VehicleMileageUnit.Kilometres => PackageUnit.Kilometres,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "The mileage unit has no shared equivalent.")
    };

    internal static VehicleMileageUnit FromPackage(PackageUnit unit) => unit switch
    {
        PackageUnit.Miles => VehicleMileageUnit.Miles,
        PackageUnit.Kilometres => VehicleMileageUnit.Kilometres,
        _ => throw new ArgumentOutOfRangeException(nameof(unit), unit, "The shared mileage unit has no Pegasus equivalent.")
    };

    public static MotMileageEstimate Estimate(IReadOnlyList<MotTestObservation> observations, DateOnly asOf, DateOnly? firstRegisteredOn = null) =>
        MotMileageEstimationPolicy.Estimate(Observations(observations), asOf, firstRegisteredOn);

    public static VehicleMileageCalculation? Calculate(IReadOnlyList<MotTestObservation> observations)
    {
        var reading = PackagePolicy.Calculate(Observations(observations));
        return reading is null ? null : new VehicleMileageCalculation(
            reading.Value, FromPackage(reading.Unit), reading.ObservedOn,
            reading.MethodKey, reading.MethodVersion, reading.SupportingObservationCount);
    }
}
