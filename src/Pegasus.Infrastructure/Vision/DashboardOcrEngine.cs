using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Pegasus.Core.ImageIntake;
using SkiaSharp;

namespace Pegasus.Infrastructure.Vision;

/// <summary>
/// Local PP-OCRv6 line reader. The detector uses connected components and a
/// rectangular unclip in place of OpenCV/Clipper; Skia's interpolation is not
/// OpenCV's. Returned lines are provisional until the parity measurement.
/// </summary>
public sealed class DashboardOcrEngine : IDisposable
{
    private readonly InferenceSession detector;
    private readonly InferenceSession recognizer;
    private readonly string[] alphabet;
    private sealed record Detected(DashboardTextBox Box, SKPoint TopLeft, SKPoint TopRight, SKPoint BottomLeft);

    public DashboardOcrEngine(byte[] detectionModel, byte[] recognitionModel)
    {
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        detector = new InferenceSession(detectionModel, options);
        recognizer = new InferenceSession(recognitionModel, options);
        var chars = recognizer.ModelMetadata.CustomMetadataMap["character"].Split('\n');
        alphabet = ["", .. chars, " "];
    }

    public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes)
    {
        using var image = DecodeOriented(imageBytes);
        if (image is null) return [];
        var boxes = new List<Detected>();
        DetectView(image, 0, 0, image.Width, image.Height, 500, boxes);
        DetectView(image, 0, 0, image.Width, image.Height, 900, boxes);
        foreach (var y in new[] { 0.0, 0.4 })
        foreach (var x in new[] { 0.0, 0.4 })
            DetectView(image, (int)(image.Width * x), (int)(image.Height * y),
                (int)(image.Width * (x + 0.6)), (int)(image.Height * (y + 0.6)), 600, boxes);
        var selected = boxes.OrderByDescending(item => (item.Box.Right - item.Box.Left) * (item.Box.Bottom - item.Box.Top)).Take(40).ToArray();
        var crops = new List<(DashboardTextBox Box, SKBitmap Bitmap)>();
        try
        {
            foreach (var detection in selected)
            {
                var crop = PrepareCrop(image, detection);
                if (crop is not null) crops.Add((detection.Box, crop));
            }

            return RecognizeCrops(crops);
        }
        finally
        {
            foreach (var (_, bitmap) in crops) bitmap.Dispose();
        }
    }

    // OpenCV's default JPEG decode applies EXIF orientation before detection.
    private static SKBitmap? DecodeOriented(ReadOnlyMemory<byte> imageBytes)
    {
        using var stream = new SKMemoryStream(imageBytes.ToArray());
        using var codec = SKCodec.Create(stream);
        if (codec is null) return null;
        var source = SKBitmap.Decode(codec);
        if (source is null || codec.EncodedOrigin == SKEncodedOrigin.TopLeft) return source;
        var origin = codec.EncodedOrigin;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var result = new SKBitmap(swap ? source.Height : source.Width, swap ? source.Width : source.Height,
            SKColorType.Rgba8888, SKAlphaType.Opaque);
        try
        {
            for (var y = 0; y < result.Height; y++)
            for (var x = 0; x < result.Width; x++)
            {
                var (sx, sy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (source.Width - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (source.Width - 1 - x, source.Height - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, source.Height - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (y, source.Height - 1 - x),
                    SKEncodedOrigin.RightBottom => (source.Width - 1 - y, source.Height - 1 - x),
                    SKEncodedOrigin.LeftBottom => (source.Width - 1 - y, x),
                    _ => (x, y)
                };
                result.SetPixel(x, y, source.GetPixel(sx, sy));
            }
        }
        finally { source.Dispose(); }
        return result;
    }

    public void Dispose()
    {
        detector.Dispose();
        recognizer.Dispose();
    }

    private void DetectView(SKBitmap image, int left, int top, int right, int bottom, int limit, List<Detected> boxes)
    {
        var width = right - left; var height = bottom - top;
        var scale = Math.Min(2.0, (double)limit / Math.Max(width, height));
        var viewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var viewHeight = Math.Max(1, (int)Math.Round(height * scale));
        using var view = ResizeLinear(image, left, top, width, height, viewWidth, viewHeight, scale, scale);
        var targetWidth = (int)Math.Round((double)viewWidth / 32) * 32;
        var targetHeight = (int)Math.Round((double)viewHeight / 32) * 32;
        if (targetWidth <= 0 || targetHeight <= 0) return;
        using var resized = ResizeLinear(view, 0, 0, viewWidth, viewHeight, targetWidth, targetHeight,
            (double)targetWidth / viewWidth, (double)targetHeight / viewHeight);
        var tensor = ImageTensor(resized, targetWidth, targetHeight);
        using var result = detector.Run([NamedOnnxValue.CreateFromTensor(detector.InputMetadata.Keys.First(), tensor)]);
        var output = result[0].AsTensor<float>();
        var outputHeight = output.Dimensions[2]; var outputWidth = output.Dimensions[3];
        var map = output.ToArray();
        foreach (var box in DashboardTextGeometry.Find(map, outputWidth, outputHeight))
        {
            // Python maps detected axis-aligned boxes back to the source view.
            var x1 = Math.Clamp((int)(Math.Round(box.Left * viewWidth / outputWidth) / scale) + left, 0, image.Width);
            var x2 = Math.Clamp((int)(Math.Round(box.Right * viewWidth / outputWidth) / scale) + left + 1, 0, image.Width);
            var y1 = Math.Clamp((int)(Math.Round(box.Top * viewHeight / outputHeight) / scale) + top, 0, image.Height);
            var y2 = Math.Clamp((int)(Math.Round(box.Bottom * viewHeight / outputHeight) / scale) + top + 1, 0, image.Height);
            var w = x2 - x1; var h = y2 - y1;
            if (w < Math.Max(8, image.Width * 0.008) || h < Math.Max(4, image.Height * 0.004)
                || (double)w / h is < 0.9 or > 14) continue;
            var candidate = new DashboardTextBox(x1, y1, x2, y2);
            SKPoint Map(DashboardTextGeometry.Point point) => new(
                (float)(Math.Round(point.X * viewWidth / outputWidth) / scale + left),
                (float)(Math.Round(point.Y * viewHeight / outputHeight) / scale + top));
            if (!boxes.Any(existing => Overlap(candidate, existing.Box) > 0.7))
                boxes.Add(new Detected(candidate, Map(box.TopLeft), Map(box.TopRight), Map(box.BottomLeft)));
        }
    }

    private static double Overlap(DashboardTextBox a, DashboardTextBox b)
    {
        var intersection = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left))
            * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return (double)intersection / Math.Max(1, Math.Min((a.Right - a.Left) * (a.Bottom - a.Top), (b.Right - b.Left) * (b.Bottom - b.Top)));
    }

    // OpenCV INTER_LINEAR uses the requested fx/fy even when the output size
    // rounds; a generic bitmap resize instead derives a different scale.
    private static SKBitmap ResizeLinear(SKBitmap source, int left, int top, int sourceWidth, int sourceHeight,
        int width, int height, double scaleX, double scaleY)
    {
        var result = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < height; y++)
        {
            var sourceY = (y + 0.5) / scaleY - 0.5;
            var y0 = (int)Math.Floor(sourceY); var fy = sourceY - y0;
            var ya = Math.Clamp(y0, 0, sourceHeight - 1); var yb = Math.Clamp(y0 + 1, 0, sourceHeight - 1);
            for (var x = 0; x < width; x++)
            {
                var sourceX = (x + 0.5) / scaleX - 0.5;
                var x0 = (int)Math.Floor(sourceX); var fx = sourceX - x0;
                var xa = Math.Clamp(x0, 0, sourceWidth - 1); var xb = Math.Clamp(x0 + 1, 0, sourceWidth - 1);
                var a = source.GetPixel(left + xa, top + ya); var b = source.GetPixel(left + xb, top + ya);
                var c = source.GetPixel(left + xa, top + yb); var d = source.GetPixel(left + xb, top + yb);
                byte Blend(byte av, byte bv, byte cv, byte dv) => (byte)Math.Clamp((int)Math.Round(
                    (av * (1 - fx) + bv * fx) * (1 - fy) + (cv * (1 - fx) + dv * fx) * fy), 0, 255);
                result.SetPixel(x, y, new SKColor(Blend(a.Red, b.Red, c.Red, d.Red),
                    Blend(a.Green, b.Green, c.Green, d.Green), Blend(a.Blue, b.Blue, c.Blue, d.Blue)));
            }
        }

        return result;
    }

    private static SKBitmap? PrepareCrop(SKBitmap image, Detected detection)
    {
        // A minimum-area rectangle becomes a parallelogram after view scaling;
        // an affine SKMatrix is the corresponding perspective transform with no
        // perspective terms. This differs from Python's axis-aligned crop.
        var p = detection.TopLeft; var r = detection.TopRight; var b = detection.BottomLeft;
        var ax = r.X - p.X; var ay = r.Y - p.Y; var bx = b.X - p.X; var by = b.Y - p.Y;
        var determinant = ax * by - ay * bx;
        if (Math.Abs(determinant) < 0.001) return null;
        var width = Math.Max(1, (int)Math.Round(Math.Sqrt(ax * ax + ay * ay)));
        var height = Math.Max(1, (int)Math.Round(Math.Sqrt(bx * bx + by * by)));
        using var warped = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var matrix = new SKMatrix
        {
            ScaleX = width * by / determinant, SkewX = -width * bx / determinant,
            SkewY = -height * ay / determinant, ScaleY = height * ax / determinant,
            TransX = width * (bx * p.Y - by * p.X) / determinant,
            TransY = height * (ay * p.X - ax * p.Y) / determinant,
            Persp2 = 1
        };
        using (var canvas = new SKCanvas(warped))
        {
            canvas.SetMatrix(matrix);
            canvas.DrawBitmap(image, 0, 0);
        }
        using var grey = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var values = new byte[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = warped.GetPixel(x, y);
            values[y * width + x] = (byte)Math.Clamp((int)Math.Round(0.299 * pixel.Red + 0.587 * pixel.Green + 0.114 * pixel.Blue), 0, 255);
        }

        var ordered = values.Order().ToArray();
        var low = Percentile(ordered, 0.05); var high = Percentile(ordered, 0.95);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var value = (byte)Math.Clamp((values[y * width + x] - low) * 255 / Math.Max(high - low, 1), 0, 255);
            grey.SetPixel(x, y, new SKColor(value, value, value));
        }

        // Sample the virtual 3x cubic enlargement without allocating it.
        return grey.Copy();
    }

    private static double Percentile(byte[] values, double fraction)
    {
        var position = (values.Length - 1) * fraction; var lower = (int)position;
        return values[lower] + (values[Math.Min(values.Length - 1, lower + 1)] - values[lower]) * (position - lower);
    }

    private static DenseTensor<float> ImageTensor(SKBitmap image, int width, int height)
    {
        var tensor = new DenseTensor<float>([1, 3, height, width]);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = image.GetPixel(x, y);
            tensor[0, 0, y, x] = (pixel.Blue / 255f - 0.5f) / 0.5f;
            tensor[0, 1, y, x] = (pixel.Green / 255f - 0.5f) / 0.5f;
            tensor[0, 2, y, x] = (pixel.Red / 255f - 0.5f) / 0.5f;
        }

        return tensor;
    }

    // Compute the two-stage cubic enlargement and linear reduction on demand,
    // without allocating a bitmap with nine times the source area.
    private static byte SampleTripleLinear(SKBitmap image, int x, int y, int targetWidth, int targetHeight)
    {
        var virtualWidth = image.Width * 3; var virtualHeight = image.Height * 3;
        var sx = (x + 0.5) * virtualWidth / targetWidth - 0.5;
        var sy = (y + 0.5) * virtualHeight / targetHeight - 0.5;
        var ix = (int)Math.Floor(sx); var iy = (int)Math.Floor(sy);
        var fx = sx - ix; var fy = sy - iy;
        var x0 = Math.Clamp(ix, 0, virtualWidth - 1); var x1 = Math.Clamp(ix + 1, 0, virtualWidth - 1);
        var y0 = Math.Clamp(iy, 0, virtualHeight - 1); var y1 = Math.Clamp(iy + 1, 0, virtualHeight - 1);
        var a = CubicSample(image, x0, y0); var b = CubicSample(image, x1, y0);
        var c = CubicSample(image, x0, y1); var d = CubicSample(image, x1, y1);
        return (byte)Math.Clamp((int)Math.Round((a * (1 - fx) + b * fx) * (1 - fy)
            + (c * (1 - fx) + d * fx) * fy), 0, 255);
    }

    private static byte CubicSample(SKBitmap image, int x, int y)
    {
        var sx = (x + 0.5) / 3 - 0.5; var sy = (y + 0.5) / 3 - 0.5;
        var ix = (int)Math.Floor(sx); var iy = (int)Math.Floor(sy);
        double total = 0;
        for (var dy = -1; dy <= 2; dy++)
        for (var dx = -1; dx <= 2; dx++)
        {
            var px = Math.Clamp(ix + dx, 0, image.Width - 1); var py = Math.Clamp(iy + dy, 0, image.Height - 1);
            total += image.GetPixel(px, py).Red * CubicWeight(sx - ix - dx) * CubicWeight(sy - iy - dy);
        }

        return (byte)Math.Clamp((int)Math.Round(total), 0, 255);
    }

    private static double CubicWeight(double distance)
    {
        const double a = -0.75;
        var x = Math.Abs(distance);
        return x <= 1 ? (a + 2) * x * x * x - (a + 3) * x * x + 1
            : x < 2 ? a * x * x * x - 5 * a * x * x + 8 * a * x - 4 * a : 0;
    }

    private DashboardTextLine[] RecognizeCrops(List<(DashboardTextBox Box, SKBitmap Bitmap)> crops)
    {
        var sorted = crops.Select((crop, index) => (crop.Box, crop.Bitmap, Index: index))
            .OrderBy(crop => (double)crop.Bitmap.Width / crop.Bitmap.Height).ToArray();
        var output = new DashboardTextLine?[crops.Count];
        for (var first = 0; first < sorted.Length; first += 6)
        {
            var batch = sorted.Skip(first).Take(6).ToArray();
            var ratio = Math.Max(320.0 / 48, batch.Max(crop => (double)crop.Bitmap.Width / crop.Bitmap.Height));
            var width = (int)(48 * ratio);
            var tensor = new DenseTensor<float>([batch.Length, 3, 48, width]);
            for (var index = 0; index < batch.Length; index++)
            {
                var image = batch[index].Bitmap;
                var resizedWidth = Math.Min(width, (int)Math.Ceiling(48.0 * image.Width / image.Height));
                for (var y = 0; y < 48; y++)
                for (var x = 0; x < resizedWidth; x++)
                {
                    var value = (SampleTripleLinear(image, x, y, resizedWidth, 48) / 255f - 0.5f) / 0.5f;
                    for (var channel = 0; channel < 3; channel++) tensor[index, channel, y, x] = value;
                }
            }

            using var results = recognizer.Run([NamedOnnxValue.CreateFromTensor(recognizer.InputMetadata.Keys.First(), tensor)]);
            var predictions = results[0].AsTensor<float>();
            for (var index = 0; index < batch.Length; index++)
            {
                var text = new StringBuilder(); var scores = new List<double>(); var previous = -1;
                for (var step = 0; step < predictions.Dimensions[1]; step++)
                {
                    var best = 0; var probability = float.MinValue;
                    for (var c = 0; c < predictions.Dimensions[2]; c++)
                    {
                        var value = predictions[index, step, c];
                        if (value > probability) { probability = value; best = c; }
                    }

                    if (best != 0 && best != previous && best < alphabet.Length)
                    {
                        text.Append(alphabet[best]); scores.Add(Math.Round(probability, 5));
                    }
                    previous = best;
                }

                var confidence = scores.Count == 0 ? 0 : Math.Round(scores.Average(), 3);
                output[batch[index].Index] = new DashboardTextLine(text.ToString(), confidence, batch[index].Box);
            }
        }

        return output.Where(line => line is not null).Select(line => line!).ToArray();
    }
}
