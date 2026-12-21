using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class VehicleLookupPicksTests
{
    [Theory]
    [InlineData(VehicleLookupPick.Make, "FORD", "FORD", null, true)]
    [InlineData(VehicleLookupPick.Make, "FORD", " FORD ", null, true)]
    [InlineData(VehicleLookupPick.Make, "FORD", "Ford", null, false)]
    [InlineData(VehicleLookupPick.Make, "FORD", null, null, false)]
    [InlineData(VehicleLookupPick.Mileage, "60000", "60000", "miles", true)]
    [InlineData(VehicleLookupPick.Mileage, "60000", "60000", null, true)]
    [InlineData(VehicleLookupPick.Mileage, "60000", "60000", "km", false)]
    [InlineData(VehicleLookupPick.Mileage, "60000", "61000", "miles", false)]
    public void ARowMatchesOnlyWhatTheCaseAlreadyHolds(
        VehicleLookupPick pick, string offered, string? held, string? unit, bool matches) =>
        Assert.Equal(matches, VehicleLookupPicks.Matches(pick, offered, held, unit));
}
