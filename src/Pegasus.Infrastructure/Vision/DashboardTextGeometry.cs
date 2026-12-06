namespace Pegasus.Infrastructure.Vision;

/// <summary>
/// In-house DB post-processing: eight-connected components replace OpenCV contours;
/// convex-hull edge orientations give minimum-area rectangles; rectangular expansion
/// replaces Clipper's round-corner offset. The scoring mask samples pixel centres.
/// </summary>
internal static class DashboardTextGeometry
{
    internal readonly record struct Point(double X, double Y);
    internal readonly record struct Box(double Left, double Top, double Right, double Bottom, Point TopLeft, Point TopRight, Point BottomRight, Point BottomLeft);
    private readonly record struct Rectangle(double Angle, double MinX, double MinY, double MaxX, double MaxY)
    {
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
        public double Area => Width * Height;
    }

    public static IReadOnlyList<Box> Find(float[] map, int width, int height, double threshold = 0.3,
        double boxThreshold = 0.5, double unclipRatio = 1.6)
    {
        // RapidOCR dilates the >0.3 mask with a 2x2 kernel anchored at (1,1).
        var mask = new bool[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var foreground = false;
            for (var dy = -1; dy <= 0; dy++)
            for (var dx = -1; dx <= 0; dx++)
                if (x + dx >= 0 && y + dy >= 0 && map[(y + dy) * width + x + dx] > threshold)
                    foreground = true;
            mask[y * width + x] = foreground;
        }

        var visited = new bool[width * height];
        var queue = new Queue<int>();
        var boxes = new List<Box>();
        for (var start = 0; start < map.Length && boxes.Count < 1000; start++)
        {
            if (visited[start] || !mask[start]) continue;
            visited[start] = true;
            queue.Enqueue(start);
            var boundary = new List<Point>();
            while (queue.TryDequeue(out var pixel))
            {
                var x = pixel % width;
                var y = pixel / width;
                var edge = false;
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    var nx = x + dx;
                    var ny = y + dy;
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                    {
                        edge = true;
                        continue;
                    }

                    var next = ny * width + nx;
                    if (!mask[next]) { edge = true; continue; }
                    if (!visited[next]) { visited[next] = true; queue.Enqueue(next); }
                }

                if (edge) boundary.Add(new Point(x, y));
            }

            var hull = ConvexHull(boundary);
            if (hull.Count < 3) continue;
            var rectangle = MinimumRectangle(hull);
            if (Math.Min(rectangle.Width, rectangle.Height) < 3 || Mean(map, width, height, rectangle) < boxThreshold) continue;
            var perimeter = 2 * (rectangle.Width + rectangle.Height);
            if (perimeter <= 0) continue;
            var distance = rectangle.Area * unclipRatio / perimeter;
            // RapidOCR's integer polygon offset truncates the input vertices before
            // expanding them. Retain the original floating-point area and perimeter
            // for the distance, then use the integer polygon for the rectangle.
            var integerHull = ConvexHull(Corners(rectangle)
                .Select(point => new Point((long)point.X, (long)point.Y)).ToList());
            if (integerHull.Count < 3) continue;
            var integerRectangle = MinimumRectangle(integerHull);
            var expanded = integerRectangle with
            {
                MinX = integerRectangle.MinX - distance,
                MinY = integerRectangle.MinY - distance,
                MaxX = integerRectangle.MaxX + distance,
                MaxY = integerRectangle.MaxY + distance
            };
            if (Math.Min(expanded.Width, expanded.Height) < 5) continue;
            var points = Corners(expanded);
            var horizontal = points.OrderBy(point => point.X).ToArray();
            var leftPair = horizontal[..2].OrderBy(point => point.Y).ToArray();
            var rightPair = horizontal[2..].OrderBy(point => point.Y).ToArray();
            boxes.Add(new Box(points.Min(point => point.X), points.Min(point => point.Y),
                points.Max(point => point.X), points.Max(point => point.Y),
                leftPair[0], rightPair[0], rightPair[1], leftPair[1]));
        }

        return boxes;
    }

    private static List<Point> ConvexHull(List<Point> points)
    {
        var sorted = points.Distinct().OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        if (sorted.Length < 3) return [.. sorted];
        var hull = new List<Point>();
        foreach (var point in sorted)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }

        var lower = hull.Count;
        for (var index = sorted.Length - 2; index >= 0; index--)
        {
            var point = sorted[index];
            while (hull.Count > lower && Cross(hull[^2], hull[^1], point) <= 0) hull.RemoveAt(hull.Count - 1);
            hull.Add(point);
        }

        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    private static double Cross(Point a, Point b, Point c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static Rectangle MinimumRectangle(List<Point> hull)
    {
        var best = new Rectangle(0, 0, 0, double.PositiveInfinity, double.PositiveInfinity);
        for (var index = 0; index < hull.Count; index++)
        {
            var a = hull[index];
            var b = hull[(index + 1) % hull.Count];
            var angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
            var cosine = Math.Cos(angle);
            var sine = Math.Sin(angle);
            var minX = double.PositiveInfinity; var minY = double.PositiveInfinity;
            var maxX = double.NegativeInfinity; var maxY = double.NegativeInfinity;
            foreach (var point in hull)
            {
                var x = point.X * cosine + point.Y * sine;
                var y = -point.X * sine + point.Y * cosine;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }

            var rectangle = new Rectangle(angle, minX, minY, maxX, maxY);
            if (rectangle.Area < best.Area) best = rectangle;
        }

        return best;
    }

    private static Point[] Corners(Rectangle rectangle)
    {
        var cosine = Math.Cos(rectangle.Angle); var sine = Math.Sin(rectangle.Angle);
        Point Rotate(double x, double y) => new(x * cosine - y * sine, x * sine + y * cosine);
        return [Rotate(rectangle.MinX, rectangle.MinY), Rotate(rectangle.MaxX, rectangle.MinY),
            Rotate(rectangle.MaxX, rectangle.MaxY), Rotate(rectangle.MinX, rectangle.MaxY)];
    }

    private static double Mean(float[] map, int width, int height, Rectangle rectangle)
    {
        var corners = Corners(rectangle);
        var left = Math.Max(0, (int)Math.Floor(corners.Min(point => point.X)));
        var right = Math.Min(width - 1, (int)Math.Ceiling(corners.Max(point => point.X)));
        var top = Math.Max(0, (int)Math.Floor(corners.Min(point => point.Y)));
        var bottom = Math.Min(height - 1, (int)Math.Ceiling(corners.Max(point => point.Y)));
        var cosine = Math.Cos(rectangle.Angle); var sine = Math.Sin(rectangle.Angle);
        double sum = 0; var count = 0;
        for (var y = top; y <= bottom; y++)
        for (var x = left; x <= right; x++)
        {
            var px = x * cosine + y * sine; var py = -x * sine + y * cosine;
            if (px < rectangle.MinX || px > rectangle.MaxX || py < rectangle.MinY || py > rectangle.MaxY) continue;
            sum += map[y * width + x]; count++;
        }

        return count == 0 ? 0 : sum / count;
    }
}
