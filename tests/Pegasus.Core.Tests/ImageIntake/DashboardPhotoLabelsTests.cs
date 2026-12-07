using Pegasus.Core.ImageIntake;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardPhotoLabelsTests
{
    [Theory]
    [InlineData("QDOS", "7_ClientVehicleMileageImagejpg-V1.jpg", true)]
    [InlineData("QDOS", "2_CLVmileage-V1.jpg", true)]
    [InlineData("QDOS", "ClientVehicleDashImageNoMileageShown-V1.jpg", false)]
    [InlineData("AMS", "Podometer 1.jpg", true)]
    [InlineData("AMS", "Vehicle 1.jpg", false)]
    [InlineData("OTHER", "Mileage.jpg", false)]
    public void PrincipalNamesLabelEvidence(string principal, string fileName, bool expected) =>
        Assert.Equal(expected, DashboardPhotoLabels.IsDashboard(null, principal, fileName));

    [Fact]
    public void CaptureDashboardStepIsLabelledRegardlessOfName() =>
        Assert.True(DashboardPhotoLabels.IsDashboard(PhotoCaptureItemKind.Dashboard, null, "image.jpg"));
}
