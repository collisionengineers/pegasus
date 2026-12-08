using Pegasus.Core.Vehicle;
using PackageUnit = CollisionEngineers.VehicleLookup.VehicleMileageUnit;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class MotMileagePackageTests
{
    [Theory]
    [InlineData(VehicleMileageUnit.Miles, PackageUnit.Miles)]
    [InlineData(VehicleMileageUnit.Kilometres, PackageUnit.Kilometres)]
    public void EachUnitMapsByNameBothWays(VehicleMileageUnit pegasus, PackageUnit package)
    {
        Assert.Equal(package, MotMileagePackage.ToPackage(pegasus));
        Assert.Equal(pegasus, MotMileagePackage.FromPackage(package));
    }

    [Fact]
    public void AnUnknownUnitIsRefusedEachWay()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => MotMileagePackage.ToPackage((VehicleMileageUnit)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => MotMileagePackage.FromPackage((PackageUnit)99));
    }

    [Fact]
    public void AKilometreReadingReachesThePackageAsKilometres()
    {
        // 16,093 km is 10,000 miles; read as miles it would stay 16,093.
        MotTestObservation[] history =
            [new(new DateOnly(2026, 1, 2), "PASSED", null, 16_093, VehicleMileageUnit.Kilometres)];

        var calculation = Assert.IsType<VehicleMileageCalculation>(MotMileagePackage.Calculate(history));

        Assert.Equal(VehicleMileageUnit.Miles, calculation.Unit);
        Assert.Equal(10_000, calculation.Value);
    }
}
