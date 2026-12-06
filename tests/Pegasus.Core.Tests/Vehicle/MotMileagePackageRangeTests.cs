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

    [Theory]
    [InlineData("recent-low", 91377L, 94311L, 2026, 12, 2, 2026, 12, 4, MotMileageRangeOutcome.FailedLow)]
    [InlineData("photo-low", 48250L, 135185L, 2026, 8, 17, 2026, 11, 9, MotMileageRangeOutcome.FailedLow)]
    [InlineData("dropped-digit", 9301L, 35784L, 2026, 5, 5, 2026, 11, 12, MotMileageRangeOutcome.FailedLow)]
    [InlineData("placeholder", 1001L, 27038L, 2026, 2, 24, 2026, 11, 12, MotMileageRangeOutcome.FailedLow)]
    [InlineData("sequence", 23456L, 105342L, 2026, 6, 9, 2026, 11, 12, MotMileageRangeOutcome.FailedLow)]
    [InlineData("unit-flip", 463460L, 278922L, 2026, 8, 27, 2026, 12, 2, MotMileageRangeOutcome.FailedHigh)]
    public void KnownWrongFiguresFailAgainstTheirLatestTrustedMot(
        string name, long figure, long mot, int motYear, int motMonth, int motDay,
        int caseYear, int caseMonth, int caseDay, MotMileageRangeOutcome expected)
    {
        Assert.NotEmpty(name);
        // R6 measured full histories; this isolates each latest trusted point.
        var history = new[] { new MotTestObservation(new DateOnly(motYear, motMonth, motDay), "PASSED", null, mot, VehicleMileageUnit.Miles) };
        var candidate = Figure(figure, VehicleMileageUnit.Miles) with
        {
            ObservedAt = new DateTimeOffset(caseYear, caseMonth, caseDay, 0, 0, 0, TimeSpan.Zero)
        };
        Assert.Equal(expected, MotMileagePackage.Check(history, candidate).Outcome);
    }

    [Theory]
    [InlineData(60000L, MotMileageRangeOutcome.Passed)]
    [InlineData(16000L, MotMileageRangeOutcome.FailedLow)]
    public void ADocumentCanBeCheckedWhenTheLookupArrivesLater(long figure, MotMileageRangeOutcome expected)
    {
        var history = new[]
        {
            new MotTestObservation(new DateOnly(2025, 11, 11), "PASSED", null, 47000, VehicleMileageUnit.Miles),
            new MotTestObservation(new DateOnly(2026, 11, 11), "PASSED", null, 58000, VehicleMileageUnit.Miles)
        };
        var result = MotMileagePackage.Check(history, Figure(figure, VehicleMileageUnit.Miles));
        Assert.Equal(expected, result.Outcome);
    }

    [Fact]
    public void AHighOdometerHistoryRejectsALowKilometreDashboardReading()
    {
        var history = new[] { new MotTestObservation(new DateOnly(2026, 11, 20), "PASSED", null, 75000, VehicleMileageUnit.Miles) };
        var result = MotMileagePackage.Check(history, Figure(58425, VehicleMileageUnit.Kilometres));
        Assert.Equal(MotMileageRangeOutcome.FailedLow, result.Outcome);
        Assert.Equal(36304, result.FigureMiles);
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
