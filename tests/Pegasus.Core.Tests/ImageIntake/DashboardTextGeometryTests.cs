using Pegasus.Infrastructure.Vision;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardTextGeometryTests
{
    [Fact]
    public void ExpandsAHighProbabilityRectangle()
    {
        const int size = 40;
        var map = new float[size * size];
        for (var y = 10; y <= 19; y++)
        for (var x = 10; x <= 29; x++)
            map[y * size + x] = 0.95f;

        var box = Assert.Single(DashboardTextGeometry.Find(map, size, size));
        Assert.True(box.Left < 10);
        Assert.True(box.Top < 10);
        Assert.True(box.Right > 29);
        Assert.True(box.Bottom > 19);
    }

    [Fact]
    public void EmptyMapHasNoTextBoxes() =>
        Assert.Empty(DashboardTextGeometry.Find(new float[400], 20, 20));
}
