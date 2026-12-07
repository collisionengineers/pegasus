namespace Pegasus.Infrastructure.Vision;

/// <summary>
/// In-house DB post-processing: foreground components and enclosed background
/// components supply outer and hole contours;
/// convex-hull edge orientations give minimum-area rectangles. A rounded integer
/// offset matches the detector's rectangle expansion without a polygon dependency.
/// The scoring mask fills the integer rectangle, including its edge pixels.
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

    public static IReadOnlyList<Box> Find(ReadOnlySpan<float> map, int width, int height, double threshold = 0.3,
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
        var contours = new List<(int Start, List<Point> Boundary)>();
        var boxes = new List<Box>();
        for (var start = 0; start < map.Length; start++)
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

            contours.Add((start, boundary));
        }

        // Eight-connected foreground pairs with four-connected background.
        // A background component not touching the edge is a contour hole;
        // its four-adjacent foreground pixels are its contour boundary.
        Array.Clear(visited);
        for (var start = 0; start < map.Length; start++)
        {
            if (visited[start] || mask[start]) continue;
            visited[start] = true;
            queue.Enqueue(start);
            var boundary = new List<Point>();
            var touchesEdge = false;
            while (queue.TryDequeue(out var pixel))
            {
                var x = pixel % width; var y = pixel / width;
                if (x == 0 || y == 0 || x == width - 1 || y == height - 1) touchesEdge = true;
                Visit(x - 1, y); Visit(x + 1, y); Visit(x, y - 1); Visit(x, y + 1);
                void Visit(int nx, int ny)
                {
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height) return;
                    var next = ny * width + nx;
                    if (mask[next]) { boundary.Add(new Point(nx, ny)); return; }
                    if (!visited[next]) { visited[next] = true; queue.Enqueue(next); }
                }
            }
            if (!touchesEdge) contours.Add((start, boundary));
        }

        // findContours(RETR_LIST) returns reverse raster discovery order and
        // RapidOCR examines at most 1,000 input contours, not 1,000 outputs.
        foreach (var (_, boundary) in contours.OrderByDescending(item => item.Start).Take(1000))
        {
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
                .Select(point => new Point((long)(float)point.X, (long)(float)point.Y)).ToList());
            if (integerHull.Count < 3) continue;
            var expandedHull = ConvexHull(RoundedOffset(integerHull, distance));
            if (expandedHull.Count < 3) continue;
            var expanded = MinimumRectangle(expandedHull);
            if (Math.Min(expanded.Width, expanded.Height) < 5) continue;
            var points = Corners(expanded).Select(point => new Point((float)point.X, (float)point.Y)).ToArray();
            var horizontal = points.OrderBy(point => point.X).ToArray();
            var leftPair = horizontal[..2].OrderBy(point => point.Y).ToArray();
            var rightPair = horizontal[2..].OrderBy(point => point.Y).ToArray();
            boxes.Add(new Box(points.Min(point => point.X), points.Min(point => point.Y),
                points.Max(point => point.X), points.Max(point => point.Y),
                leftPair[0], rightPair[0], rightPair[1], leftPair[1]));
        }

        return boxes;
    }

    // For a convex rectangle the rounded offset can be constructed directly:
    // move each edge out by area * ratio / perimeter, sampling its corner arc
    // at 0.25-pixel tolerance and rounding the points to the integer grid.
    private static List<Point> RoundedOffset(List<Point> polygon, double distance)
    {
        var normals = new Point[polygon.Count];
        for (var index = 0; index < polygon.Count; index++)
        {
            var a = polygon[index]; var b = polygon[(index + 1) % polygon.Count];
            var dx = b.X - a.X; var dy = b.Y - a.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            normals[index] = length == 0 ? new Point(0, 0) : new Point(dy / length, -dx / length);
        }
        var steps = Math.Min(Math.PI / Math.Acos(1 - Math.Min(0.25, distance * 0.25) / distance), distance * Math.PI);
        var sine = Math.Sin(2 * Math.PI / steps); var cosine = Math.Cos(2 * Math.PI / steps);
        var points = new List<Point>();
        for (var index = 0; index < polygon.Count; index++)
        {
            var point = polygon[index]; var previous = normals[(index + polygon.Count - 1) % polygon.Count];
            var current = normals[index];
            var cross = Math.Clamp(previous.X * current.Y - current.X * previous.Y, -1, 1);
            var dot = previous.X * current.X + previous.Y * current.Y;
            void Add(double x, double y) => points.Add(new Point(
                Math.Round(point.X + x * distance, MidpointRounding.AwayFromZero),
                Math.Round(point.Y + y * distance, MidpointRounding.AwayFromZero)));
            if (Math.Abs(cross * distance) < 1 && dot > 0) { Add(previous.X, previous.Y); continue; }
            if (cross < 0) { Add(previous.X, previous.Y); points.Add(point); Add(current.X, current.Y); continue; }
            var count = Math.Max((int)Math.Round(steps / (2 * Math.PI) * Math.Abs(Math.Atan2(cross, dot)), MidpointRounding.AwayFromZero), 1);
            var x = previous.X; var y = previous.Y;
            for (var step = 0; step < count; step++)
            {
                Add(x, y);
                (x, y) = (x * cosine - sine * y, x * sine + y * cosine);
            }
            Add(current.X, current.Y);
        }
        return points;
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

    private static double Mean(ReadOnlySpan<float> map, int width, int height, Rectangle rectangle)
    {
        var corners = Corners(rectangle);
        var left = Math.Max(0, (int)Math.Floor(corners.Min(point => point.X)));
        var right = Math.Min(width - 1, (int)Math.Ceiling(corners.Max(point => point.X)));
        var top = Math.Max(0, (int)Math.Floor(corners.Min(point => point.Y)));
        var bottom = Math.Min(height - 1, (int)Math.Ceiling(corners.Max(point => point.Y)));
        var low = Enumerable.Repeat(int.MaxValue, bottom - top + 1).ToArray();
        var high = Enumerable.Repeat(int.MinValue, bottom - top + 1).ToArray();
        var vertices = corners.Select(point => (
            X: (int)((float)point.X - left) + left,
            Y: (int)((float)point.Y - top) + top)).ToArray();
        for (var index = 0; index < vertices.Length; index++)
        {
            var (x, y) = vertices[index]; var (endX, endY) = vertices[(index + 1) % vertices.Length];
            if (x > endX) { (x, endX) = (endX, x); (y, endY) = (endY, y); }
            var dx = endX - x; var dy = Math.Abs(endY - y); var yStep = y < endY ? 1 : -1;
            void Mark()
            {
                if (y < top || y > bottom) return;
                var row = y - top;
                low[row] = Math.Min(low[row], x);
                high[row] = Math.Max(high[row], x);
            }
            if (dx >= dy)
            {
                var error = dx - 2 * dy;
                for (var step = 0; step <= dx; step++)
                {
                    Mark();
                    if (error < 0) { y += yStep; error += 2 * dx; }
                    x++; error -= 2 * dy;
                }
            }
            else
            {
                var error = dy - 2 * dx;
                for (var step = 0; step <= dy; step++)
                {
                    Mark();
                    if (error < 0) { x++; error += 2 * dy; }
                    y += yStep; error -= 2 * dx;
                }
            }
        }
        double sum = 0; var count = 0;
        for (var y = top; y <= bottom; y++)
        for (var x = Math.Max(left, low[y - top]); x <= Math.Min(right, high[y - top]); x++)
        {
            sum += map[y * width + x]; count++;
        }

        return count == 0 ? 0 : sum / count;
    }
}
