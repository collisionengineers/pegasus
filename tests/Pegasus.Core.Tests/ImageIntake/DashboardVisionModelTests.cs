using Pegasus.Infrastructure.Vision;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardVisionModelTests
{
    [Fact]
    public void EmbeddedDashboardModelsMatchTheirPins()
    {
        var models = DashboardVisionModels.LoadVerified();
        Assert.Equal(9_929_594, models.Detection.Length);
        Assert.Equal(21_234_383, models.Recognition.Length);
    }
}
