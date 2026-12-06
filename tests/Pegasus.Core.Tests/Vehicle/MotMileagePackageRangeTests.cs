using CollisionEngineers.MotMileage;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class MotMileagePackageRangeTests
{
    private static readonly DateTimeOffset Date = new(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WithoutHistoryTheFigureCannotBeChecked()
    {
        var result = MotMileagePackage.Check([], Figure(51617, VehicleMileageUnit.Miles));
        Assert.Equal(MotMileageRangeOutcome.CannotCheck, result.Outcome);
        Assert.Equal(MotMileageRangeCheckReason.NoMotHistory, result.Reason);
        Assert.Null(result.FloorMiles);
        Assert.Null(result.CeilingMiles);
    }

    [Fact]
    public void AReadingNineMilesBelowARecentMotPasses()
    {
        var history = new[] { new MotTestObservation(new DateOnly(2026, 11, 23), "PASSED", null, 51626, VehicleMileageUnit.Miles) };
        var result = MotMileagePackage.Check(history, Figure(51617, VehicleMileageUnit.Miles));
        Assert.Equal(MotMileageRangeOutcome.Passed, result.Outcome);
    }

    [Fact]
    public void AReadingBetweenTwoMotsUsesTheApprovedBetweenReadingAllowance()
    {
        var history = new[]
        {
            new MotTestObservation(new DateOnly(2024, 1, 1), "PASSED", null, 46500, VehicleMileageUnit.Miles),
            new MotTestObservation(new DateOnly(2025, 1, 1), "PASSED", null, 83100, VehicleMileageUnit.Miles)
        };
        var candidate = Figure(83095, VehicleMileageUnit.Miles) with
        {
            ObservedAt = new DateTimeOffset(2024, 12, 31, 0, 0, 0, TimeSpan.Zero)
        };
        var result = MotMileagePackage.Check(history, candidate);
        Assert.Equal(MotMileageRangeOutcome.Passed, result.Outcome);
        Assert.Equal(MotMileageRangeCheckReason.BetweenReadings, result.Reason);
    }

    [Fact]
    public void FigureAgreementConvertsTheUnitsBeforeChecking()
    {
        var reference = Figure(10000, VehicleMileageUnit.Miles);
        var sameDistanceInKilometres = Figure(16093, VehicleMileageUnit.Kilometres);
        var incompatible = Figure(4000, VehicleMileageUnit.Kilometres);
        Assert.True(MotMileagePackage.Agrees(reference, sameDistanceInKilometres, null));
        Assert.False(MotMileagePackage.Agrees(reference, incompatible, null));
    }

    private static WorkMileageCandidate Figure(long value, VehicleMileageUnit unit) =>
        new(Guid.NewGuid(), MileageCandidateSource.Document, value, unit, Date, "AA11AAA",
            MileageCandidateQualifier.Reading, MileageCheckOutcome.NotCheckedYet);
}
