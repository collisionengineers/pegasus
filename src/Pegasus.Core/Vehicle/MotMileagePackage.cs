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

    /// <summary>Checks a reading at its own date using the shared approved range.</summary>
    public static MotMileageRangeCheck Check(
        IReadOnlyList<MotTestObservation> observations, WorkMileageCandidate candidate, DateOnly? firstRegisteredOn = null) =>
        MotMileagePlausibilityPolicy.CheckRange(Observations(observations), Figure(candidate), firstRegisteredOn);

    /// <summary>Maps a package range result to the ladder's check outcome.</summary>
    public static MileageCheckOutcome CheckOutcome(MotMileageRangeOutcome outcome) => outcome switch
    {
        MotMileageRangeOutcome.Passed => MileageCheckOutcome.Passed,
        MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh => MileageCheckOutcome.Failed,
        _ => MileageCheckOutcome.CannotCheck
    };

    /// <summary>Whether this source occurrence can be checked on the named path.</summary>
    public static bool IsCheckable(WorkMileageCandidate candidate, string? registration, bool offered)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Unit is null || candidate.Qualifier != MileageCandidateQualifier.Reading) return false;
        if (offered)
        {
            if (candidate.Source is not (MileageCandidateSource.Document or MileageCandidateSource.Dashboard
                    or MileageCandidateSource.UnlabelledPhoto or MileageCandidateSource.PhotoLink
                    or MileageCandidateSource.OwnEstimate)
                || candidate.Value is not > 0 || candidate.Check != MileageCheckOutcome.NotCheckedYet
                || registration is null) return false;
        }
        else if (candidate.Source is not (MileageCandidateSource.Staff or MileageCandidateSource.Document
                     or MileageCandidateSource.Dashboard or MileageCandidateSource.UnlabelledPhoto
                     or MileageCandidateSource.PhotoLink or MileageCandidateSource.ExactMot
                     or MileageCandidateSource.OwnEstimate)
                 || candidate.Value is not >= 0)
        {
            return false;
        }

        return (!offered && (registration is null || candidate.Source == MileageCandidateSource.Staff))
            || string.IsNullOrWhiteSpace(candidate.Registration)
            || string.Equals(WorkMileagePolicy.NormalizeRegistration(candidate.Registration),
                registration, StringComparison.Ordinal);
    }

    /// <summary>Infers a photo unit only when exactly one interpretation passes and the other fails.</summary>
    public static (VehicleMileageUnit? Unit, MotMileageRangeCheck MilesCheck, bool BothFailed) InferPhotoUnit(
        IReadOnlyList<MotTestObservation> observations, WorkMileageCandidate candidate, DateOnly? firstRegisteredOn = null)
    {
        var miles = Check(observations, candidate with { Unit = VehicleMileageUnit.Miles }, firstRegisteredOn);
        var kilometres = Check(observations, candidate with { Unit = VehicleMileageUnit.Kilometres }, firstRegisteredOn);
        var milesPass = miles.Outcome == MotMileageRangeOutcome.Passed;
        var kilometresPass = kilometres.Outcome == MotMileageRangeOutcome.Passed;
        var milesFailed = miles.Outcome is MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh;
        var kilometresFailed = kilometres.Outcome is MotMileageRangeOutcome.FailedLow or MotMileageRangeOutcome.FailedHigh;
        VehicleMileageUnit? unit = milesPass && kilometresFailed ? VehicleMileageUnit.Miles
            : kilometresPass && milesFailed ? VehicleMileageUnit.Kilometres : null;
        return (unit, miles, milesFailed && kilometresFailed);
    }

    /// <summary>The car's rate used by the approved figure-agreement check.</summary>
    public static decimal? OwnMilesPerDay(MotMileageEstimate estimate) =>
        MotMileagePlausibilityPolicy.OwnMilesPerDay(estimate);

    /// <summary>The figure and no-fill reason under Pegasus's approved width limit.</summary>
    public static long? FillMiles(MotMileageEstimate? estimate) => PackagePolicy.FillMiles(estimate, WidestRangeMiles);

    /// <summary>The reason an estimate fills no mileage under the approved width limit.</summary>
    public static MotMileageNoFillReason? NoFillReason(MotMileageEstimate? estimate) =>
        PackagePolicy.NoFillReason(estimate, WidestRangeMiles);

    /// <summary>Whether the lookup policy key identifies an exact MOT reading.</summary>
    public static bool IsExactReading(string? methodKey) => methodKey == PackagePolicy.MethodKey;

    /// <summary>The shared exact-reading policy key.</summary>
    public static string ExactReadingMethodKey => PackagePolicy.MethodKey;

    /// <summary>The shared exact-reading policy version.</summary>
    public static int ExactReadingMethodVersion => PackagePolicy.MethodVersion;

    /// <summary>Checks whether two independently dated readings can both be right.</summary>
    public static bool Agrees(WorkMileageCandidate reference, WorkMileageCandidate figure, decimal? ownMilesPerDay) =>
        reference.Value is not null && reference.Unit is not null && figure.Value is not null && figure.Unit is not null
        && MotMileagePlausibilityPolicy.CheckRange(Figure(reference), Figure(figure), ownMilesPerDay).Outcome
            == MotMileageRangeOutcome.Passed;

    private static MotMileageFigure Figure(WorkMileageCandidate candidate) => new(
        candidate.Value ?? throw new ArgumentException("The reading has no value.", nameof(candidate)),
        ToPackage(candidate.Unit ?? throw new ArgumentException("The reading has no unit.", nameof(candidate))),
        DateOnly.FromDateTime(candidate.ObservedAt.UtcDateTime));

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
