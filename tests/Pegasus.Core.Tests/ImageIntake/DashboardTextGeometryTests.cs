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

    [Fact]
    public void EnclosedHoleProducesItsOwnContour()
    {
        const int size = 60;
        var map = new float[size * size];
        for (var y = 10; y < 50; y++)
        for (var x = 10; x < 50; x++)
            if (x < 20 || x >= 40 || y < 20 || y >= 40) map[y * size + x] = 0.95f;
        var boxes = DashboardTextGeometry.Find(map, size, size, boxThreshold: 0);
        Assert.Equal(2, boxes.Count);
        Assert.Contains(boxes, box => box.Left < 10 && box.Right > 49);
        Assert.Contains(boxes, box => box.Left > 10 && box.Right < 49);
    }

    [Fact]
    public void ContourCapCountsInputsEvenWhenTheyCannotBecomeBoxes()
    {
        const int size = 200;
        var map = new float[size * size];
        for (var y = 2; y < 10; y++)
        for (var x = 2; x < 10; x++) map[y * size + x] = 0.95f;
        for (var y = 20; y < 196; y += 4)
        for (var x = 20; x < 196; x += 4) map[y * size + x] = 0.95f;
        // The valid upper rectangle is discovered first, but RapidOCR examines
        // the last 1,000 input contours before filtering their minimum sizes.
        Assert.Empty(DashboardTextGeometry.Find(map, size, size));
    }
}
