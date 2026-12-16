using VehicleMileagePolicy = Pegasus.Core.Vehicle.VehicleMileagePolicy;
using MotMileageEstimate = CollisionEngineers.MotMileage.MotMileageEstimate;
using MotMileageEstimateKind = CollisionEngineers.MotMileage.MotMileageEstimateKind;
using MotMileageRangeReason = CollisionEngineers.MotMileage.MotMileageRangeReason;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

/// <summary>
/// 16 December 2026: an empty Mileage box whose MOT readings disagree (a latest
/// reading that rose too fast, a later reading that dropped) states the range
/// the lookup gave; every other range, abstention and withheld estimate reads
/// as empty.
/// </summary>
public sealed class VehicleMotReadingsDisagreeTests
{
    private const string Registration = "OE74EYP";

    private static readonly MotTestObservation[] DroppedHistory =
    [
        new(new(2024, 9, 25), "PASSED", null, 121_823, VehicleMileageUnit.Miles),
        new(new(2025, 9, 25), "PASSED", null, 21_823, VehicleMileageUnit.Miles)
    ];

    [Theory]
    [InlineData("current", VehicleLookupOutcome.Current, null)]
    [InlineData("stale", VehicleLookupOutcome.Stale, null)]
    [InlineData("partial-dvla-unavailable", VehicleLookupOutcome.Partial, "dvla_unavailable")]
    public void ADerivedLookupWhoseLaterReadingDroppedGivesItsRange(
        string row, VehicleLookupOutcome outcome, string? failureCode)
    {
        _ = row;
        var observation = DerivedObservation(outcome, failureCode, DroppedHistory);

        // A real observation carries the latest exact reading as well as the range.
        Assert.NotNull(observation.Mileage);
        var estimate = Assert.IsType<MotMileageEstimate>(observation.Estimate);
        Assert.Equal(MotMileageEstimateKind.QualifiedRange, estimate.Kind);
        Assert.Equal(MotMileageRangeReason.UnconfirmedDrop, estimate.RangeReason);

        var range = VehicleMileagePolicy.MotReadingsDisagree(observation, Registration);

        Assert.NotNull(range);
        Assert.Equal(estimate.Low, range.Low);
        Assert.Equal(estimate.High, range.High);
        Assert.NotNull(range.High);
        Assert.NotNull(VehicleMileagePolicy.MotReadingsDisagree(observation, "oe74 eyp"));
    }

    [Theory]
    [InlineData("latest-rise", MotMileageRangeReason.LatestRise, true)]
    [InlineData("unconfirmed-drop", MotMileageRangeReason.UnconfirmedDrop, true)]
    [InlineData("before-first-reading", MotMileageRangeReason.BeforeFirstReading, false)]
    [InlineData("between-odometers", MotMileageRangeReason.BetweenOdometers, false)]
    [InlineData("no-reason", null, false)]
    public void OnlyTheTwoDisagreementReasonsGiveARange(string row, MotMileageRangeReason? reason, bool gives)
    {
        _ = row;
        var observation = WithEstimate(estimate => estimate with { Low = 50_550, High = 263_115, RangeReason = reason });

        var range = VehicleMileagePolicy.MotReadingsDisagree(observation, Registration);

        Assert.Equal(gives, range is not null);
        if (gives)
        {
            Assert.Equal(new VehicleMileageDisagreement(50_550, 263_115), range);
        }
    }

    [Fact]
    public void AnEstimateThatIsNotARangeGivesNone()
    {
        var observation = WithEstimate(estimate => estimate with
        {
            Kind = MotMileageEstimateKind.Estimate,
            RangeReason = MotMileageRangeReason.LatestRise
        });

        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(observation, Registration));
    }

    [Fact]
    public void AnAbstentionOrNoEstimateGivesNone()
    {
        var withoutEstimate = DerivedObservation(VehicleLookupOutcome.Current, null, DroppedHistory) with { Estimate = null };
        var abstention = DerivedObservation(VehicleLookupOutcome.Current, null, []);

        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(withoutEstimate, Registration));
        Assert.Equal(MotMileageEstimateKind.Abstention, abstention.Estimate?.Kind);
        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(abstention, Registration));
    }

    [Theory]
    [InlineData("not-found", VehicleLookupOutcome.NotFound)]
    [InlineData("failed", VehicleLookupOutcome.Failed)]
    [InlineData("unavailable", VehicleLookupOutcome.Unavailable)]
    [InlineData("throttled", VehicleLookupOutcome.Throttled)]
    public void ANonAnsweringLookupGivesNone(string row, VehicleLookupOutcome outcome)
    {
        _ = row;
        var observation = DerivedObservation(VehicleLookupOutcome.Current, null, DroppedHistory) with { Outcome = outcome };

        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(observation, Registration));
    }

    [Fact]
    public void ARangeNeedsAMatchingRegistrationAndObservation()
    {
        var observation = DerivedObservation(VehicleLookupOutcome.Current, null, DroppedHistory);

        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(observation, "AB12CDE"));
        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(observation, null));
        Assert.Null(VehicleMileagePolicy.MotReadingsDisagree(null, Registration));
    }

    private static VehicleLookupObservation WithEstimate(Func<MotMileageEstimate, MotMileageEstimate> change)
    {
        var observation = DerivedObservation(VehicleLookupOutcome.Current, null, DroppedHistory);
        return observation with { Estimate = change(Assert.IsType<MotMileageEstimate>(observation.Estimate)) };
    }

    private static VehicleLookupObservation DerivedObservation(
        VehicleLookupOutcome outcome,
        string? failureCode,
        MotTestObservation[] tests)
    {
        var retrievedAtUtc = new DateTimeOffset(2026, 10, 9, 7, 17, 1, TimeSpan.Zero);
        var result = new VehicleLookupResult(
            Registration,
            outcome,
            "dvla-ves+dvsa-mot-history",
            "ves-1.2+mot-history-v1",
            "identity",
            retrievedAtUtc,
            retrievedAtUtc,
            retrievedAtUtc,
            new("Ford", "Transit", 2018, null, "Diesel"),
            tests,
            failureCode is null ? null : new(failureCode, Retryable: false));
        var derived = VehicleLookupProcessedOutcome.Derive(result);
        return new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            result.Outcome,
            result.Registration,
            new(
                result.Provider,
                result.ProviderVersion,
                result.ResponseIdentity,
                result.RetrievedAtUtc,
                result.EffectiveAtUtc,
                result.SourceObservedAtUtc),
            result.Vehicle,
            result.MotTests,
            derived.Mileage,
            derived.Estimate,
            result.Failure,
            retrievedAtUtc,
            EstimateNoFillReason: MotMileagePackage.NoFillReason(derived.Estimate));
    }
}
