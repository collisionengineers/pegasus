using VehicleMileagePolicy = Pegasus.Core.Vehicle.VehicleMileagePolicy;
using MotMileageEstimate = CollisionEngineers.MotMileage.MotMileageEstimate;
using MotMileageEstimateKind = CollisionEngineers.MotMileage.MotMileageEstimateKind;
using MotMileageAbstentionReason = CollisionEngineers.MotMileage.MotMileageAbstentionReason;
using MotMileageNoFillReason = CollisionEngineers.MotMileage.MotMileageNoFillReason;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

/// <summary>
/// 9 October 2026 (a.QDOS26092): a lookup that answered for the Case's
/// registration with no MOT test has no mileage to give, and says so.
/// </summary>
public sealed class VehicleNoMotHistoryTests
{
    private const string Registration = "OE74EYP";

    [Theory]
    [InlineData("current", VehicleLookupOutcome.Current, null)]
    [InlineData("stale", VehicleLookupOutcome.Stale, null)]
    [InlineData("dvsa-404", VehicleLookupOutcome.Partial, VehicleLookupFailure.DvsaNotFound)]
    [InlineData("dvla-404", VehicleLookupOutcome.Partial, VehicleLookupFailure.DvlaNotFound)]
    [InlineData("dvla-unavailable", VehicleLookupOutcome.Partial, "dvla_unavailable")]
    public void AnAnsweredLookupWithNoMotTestHasNoMotHistory(string row, VehicleLookupOutcome outcome, string? failureCode)
    {
        _ = row;
        Assert.True(VehicleMileagePolicy.HasNoMotHistory(Observation(outcome, failureCode, []), Registration));
    }

    [Fact]
    public void TheCaseRegistrationIsComparedInItsLookupForm() =>
        Assert.True(VehicleMileagePolicy.HasNoMotHistory(
            Observation(VehicleLookupOutcome.Current, null, []), "oe74 eyp"));

    [Theory]
    [InlineData("not-found", VehicleLookupOutcome.NotFound, null)]
    [InlineData("failed", VehicleLookupOutcome.Failed, "dvsa_failed_500")]
    [InlineData("unavailable", VehicleLookupOutcome.Unavailable, "dvsa_unavailable")]
    [InlineData("throttled", VehicleLookupOutcome.Throttled, "dvsa_throttled")]
    [InlineData("partial-other", VehicleLookupOutcome.Partial, "dvsa_unreadable_tests")]
    public void ALookupThatDidNotReadTheMotHistoryClaimsNothing(string row, VehicleLookupOutcome outcome, string? failureCode)
    {
        _ = row;
        Assert.False(VehicleMileagePolicy.HasNoMotHistory(Observation(outcome, failureCode, []), Registration));
    }

    [Fact]
    public void AVehicleWithAnMotTestHasHistory() =>
        Assert.False(VehicleMileagePolicy.HasNoMotHistory(
            Observation(VehicleLookupOutcome.Current, null, [new(new(2025, 9, 20), "PASSED", new(2026, 9, 24), 30_000, VehicleMileageUnit.Miles)]),
            Registration));

    [Fact]
    public void AnAnswerForAnotherRegistrationClaimsNothing() =>
        Assert.False(VehicleMileagePolicy.HasNoMotHistory(
            Observation(VehicleLookupOutcome.Current, null, []), "AB12CDE"));

    [Fact]
    public void NoLookupOrNoRegistrationClaimsNothing()
    {
        Assert.False(VehicleMileagePolicy.HasNoMotHistory(null, Registration));
        Assert.False(VehicleMileagePolicy.HasNoMotHistory(Observation(VehicleLookupOutcome.Current, null, []), null));
    }

    [Fact]
    public void NoMotHistoryAbstainsWhereTheBoxReadsNoMotHistory()
    {
        var answered = Observation(VehicleLookupOutcome.Current, null, []);
        Assert.True(VehicleMileagePolicy.HasNoMotHistory(answered, Registration));

        var estimate = MotMileagePackage.Estimate(
            answered.MotTests,
            DateOnly.FromDateTime(answered.Provenance.RetrievedAtUtc.UtcDateTime));

        Assert.Equal(MotMileageEstimateKind.Abstention, estimate.Kind);
        Assert.Equal(MotMileageAbstentionReason.NoMotHistory, estimate.AbstentionReason);
    }

    [Theory]
    [InlineData("current", VehicleLookupOutcome.Current, null)]
    [InlineData("stale", VehicleLookupOutcome.Stale, null)]
    [InlineData("partial-dvla-unavailable", VehicleLookupOutcome.Partial, "dvla_unavailable")]
    public void ADerivedLookupWhoseNewestMotIsOver18MonthsOldHasNoRecentMot(
        string row,
        VehicleLookupOutcome outcome,
        string? failureCode)
    {
        _ = row;
        MotTestObservation[] oldHistory =
        [
            new(new(2024, 3, 20), "PASSED", new(2025, 3, 19), 22_000, VehicleMileageUnit.Miles),
            new(new(2025, 3, 20), "PASSED", new(2026, 3, 19), 30_000, VehicleMileageUnit.Miles)
        ];
        var observation = DerivedObservation(outcome, failureCode, oldHistory);

        var mileage = Assert.IsType<VehicleMileageCalculation>(observation.Mileage);
        Assert.Equal(30_000L, mileage.Value);
        Assert.Equal(MotMileageNoFillReason.ReadingOlderThanLimit, observation.EstimateNoFillReason);
        Assert.True(VehicleMileagePolicy.HasNoRecentMot(observation, Registration));
        Assert.True(VehicleMileagePolicy.HasNoRecentMot(observation, "oe74 eyp"));
    }

    [Theory]
    [InlineData("single-reading", MotMileageNoFillReason.SingleReadingLifetimeProjection)]
    [InlineData("range-wider", MotMileageNoFillReason.RangeWiderThanLimit)]
    [InlineData("unconfirmed-drop", MotMileageNoFillReason.UnconfirmedDrop)]
    [InlineData("no-mot-history", MotMileageNoFillReason.NoMotHistory)]
    [InlineData("filled", null)]
    public void OtherNoFillReasonsDoNotClaimNoRecentMot(string row, MotMileageNoFillReason? reason)
    {
        _ = row;
        MotTestObservation[] tests = [new(new(2025, 3, 20), "PASSED", new(2026, 3, 19), 30_000, VehicleMileageUnit.Miles)];
        var observation = Observation(VehicleLookupOutcome.Current, null, tests) with
        {
            Mileage = MotMileagePackage.Calculate(tests),
            EstimateNoFillReason = reason
        };

        Assert.False(VehicleMileagePolicy.HasNoRecentMot(observation, Registration));
    }

    [Theory]
    [InlineData("not-found", VehicleLookupOutcome.NotFound, null)]
    [InlineData("failed", VehicleLookupOutcome.Failed, "dvsa_failed_500")]
    [InlineData("unavailable", VehicleLookupOutcome.Unavailable, "dvsa_unavailable")]
    [InlineData("throttled", VehicleLookupOutcome.Throttled, "dvsa_throttled")]
    public void ANonAnsweringLookupClaimsNoRecentMotNever(string row, VehicleLookupOutcome outcome, string? failureCode)
    {
        _ = row;
        var observation = Observation(outcome, failureCode, []) with
        {
            EstimateNoFillReason = MotMileageNoFillReason.ReadingOlderThanLimit
        };

        Assert.False(VehicleMileagePolicy.HasNoRecentMot(observation, Registration));
    }

    [Fact]
    public void NoRecentMotRequiresAMatchingRegistrationAndObservation()
    {
        MotTestObservation[] oldHistory =
        [
            new(new(2024, 3, 20), "PASSED", new(2025, 3, 19), 22_000, VehicleMileageUnit.Miles),
            new(new(2025, 3, 20), "PASSED", new(2026, 3, 19), 30_000, VehicleMileageUnit.Miles)
        ];
        var observation = DerivedObservation(VehicleLookupOutcome.Current, null, oldHistory);

        Assert.False(VehicleMileagePolicy.HasNoRecentMot(observation, "AB12CDE"));
        Assert.False(VehicleMileagePolicy.HasNoRecentMot(observation, null));
        Assert.False(VehicleMileagePolicy.HasNoRecentMot(null, Registration));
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

    private static VehicleLookupObservation Observation(
        VehicleLookupOutcome outcome,
        string? failureCode,
        IReadOnlyList<MotTestObservation> tests)
    {
        var at = new DateTimeOffset(2026, 10, 9, 7, 17, 1, TimeSpan.Zero);
        return new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            outcome,
            Registration,
            new("dvla-ves+dvsa-mot-history", "ves-1.2+mot-history-v1", "identity", at, at, at),
            null,
            tests,
            null,
            null,
            failureCode is null ? null : new(failureCode, Retryable: false),
            at);
    }
}
