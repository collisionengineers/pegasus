using System.Text;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Pegasus.Core.ImageIntake;
using SkiaSharp;

namespace Pegasus.Infrastructure.Vision;

/// <summary>
/// Local PP-OCRv6 line reader. In-house contours and offset operations replace
/// OpenCV/Clipper. Returned lines remain
/// provisional until parity has been measured.
/// </summary>
public sealed class DashboardOcrEngine : IDisposable
{
    private readonly InferenceSession detector;
    private readonly InferenceSession recognizer;
    private readonly string[] alphabet;
    private sealed record Detected(DashboardTextBox Box);
    private sealed record GreyCrop(DashboardTextBox Box, byte[] Pixels, int Width, int Height);
    private sealed record ViewDetection(DashboardTextGeometry.Point[] Points, int Sequence, int Row);

    public DashboardOcrEngine(byte[] detectionModel, byte[] recognitionModel)
    {
        // Cases contain many photographs; do not retain the CPU arena's peak
        // allocations from one photograph throughout the Worker's lifetime.
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1, EnableCpuMemArena = false };
        var detection = new InferenceSession(detectionModel, options);
        InferenceSession? recognition = null;
        try
        {
            recognition = new InferenceSession(recognitionModel, options);
            var chars = recognition.ModelMetadata.CustomMetadataMap["character"].Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
            alphabet = ["", .. chars, " "];
            detector = detection;
            recognizer = recognition;
        }
        catch
        {
            recognition?.Dispose();
            detection.Dispose();
            throw;
        }
    }

    public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var image = DecodeOriented(imageBytes, cancellationToken);
        if (image.Width < 8 || image.Height < 4) return [];
        var boxes = new List<Detected>();
        DetectView(image, 0, 0, image.Width, image.Height, 500, boxes, cancellationToken);
        DetectView(image, 0, 0, image.Width, image.Height, 900, boxes, cancellationToken);
        foreach (var y in new[] { 0.0, 0.4 })
        foreach (var x in new[] { 0.0, 0.4 })
            DetectView(image, (int)(image.Width * x), (int)(image.Height * y),
                (int)(image.Width * (x + 0.6)), (int)(image.Height * (y + 0.6)), 600, boxes, cancellationToken);
        var selected = boxes.OrderByDescending(item => (item.Box.Right - item.Box.Left) * (item.Box.Bottom - item.Box.Top)).Take(40).ToArray();
        var crops = new List<GreyCrop>();
        foreach (var detection in selected)
            crops.Add(PrepareCrop(image, detection, cancellationToken));
        return RecognizeCrops(crops, cancellationToken);
    }

    // OpenCV's default JPEG decode applies EXIF orientation before detection.
    internal static SKBitmap DecodeOriented(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
    {
        var pinned = MemoryMarshal.TryGetArray(imageBytes, out var segment)
            ? GCHandle.Alloc(segment.Array, GCHandleType.Pinned) : default;
        try
        {
            using var data = pinned.IsAllocated
                ? SKData.Create(pinned.AddrOfPinnedObject() + segment.Offset, segment.Count)
                : SKData.CreateCopy(imageBytes.Span);
            using var codec = SKCodec.Create(data);
            if (codec is null) throw new DashboardImageException(DashboardDeclineReason.RecognitionFailure);
            if ((long)codec.Info.Width * codec.Info.Height is <= 0 or > OnnxVrmRecognitionEngine.MaximumDecodedPixels)
                throw new DashboardImageException(DashboardDeclineReason.ImageDimensionsExcessive);
            var alpha = codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul;
            var source = SKBitmap.Decode(codec, new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, alpha));
            if (source is null) throw new DashboardImageException(DashboardDeclineReason.RecognitionFailure);
            if (codec.EncodedOrigin == SKEncodedOrigin.TopLeft) return source;
            var origin = codec.EncodedOrigin;
            var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            SKBitmap? result = null;
            try
            {
                result = new SKBitmap(swap ? source.Height : source.Width, swap ? source.Width : source.Height,
                    SKColorType.Rgba8888, alpha);
                var input = source.GetPixelSpan(); var output = result.GetPixelSpan();
                for (var y = 0; y < result.Height; y++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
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
                        input.Slice(sy * source.RowBytes + sx * 4, 4).CopyTo(output.Slice(y * result.RowBytes + x * 4, 4));
                    }
                }
                return result;
            }
            catch { result?.Dispose(); throw; }
            finally { source.Dispose(); }
        }
        finally { if (pinned.IsAllocated) pinned.Free(); }
    }

    public void Dispose()
    {
        detector.Dispose();
        recognizer.Dispose();
    }

    private void DetectView(SKBitmap image, int left, int top, int right, int bottom, int limit, List<Detected> boxes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var width = right - left; var height = bottom - top;
        if (width <= 0 || height <= 0) return;
        var scale = Math.Min(2.0, (double)limit / Math.Max(width, height));
        var viewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var viewHeight = Math.Max(1, (int)Math.Round(height * scale));
        using var view = ResizeLinear(image, left, top, width, height, viewWidth, viewHeight, scale, scale, cancellationToken);
        var targetWidth = (int)Math.Round((double)viewWidth / 32) * 32;
        var targetHeight = (int)Math.Round((double)viewHeight / 32) * 32;
        if (targetWidth <= 0 || targetHeight <= 0) return;
        using var resized = ResizeLinear(view, 0, 0, viewWidth, viewHeight, targetWidth, targetHeight,
            (double)targetWidth / viewWidth, (double)targetHeight / viewHeight, cancellationToken);
        var tensor = ImageTensor(resized, targetWidth, targetHeight, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var result = detector.Run([NamedOnnxValue.CreateFromTensor(detector.InputMetadata.Keys.First(), tensor)]);
        var output = result[0].AsTensor<float>();
        var outputHeight = output.Dimensions[2]; var outputWidth = output.Dimensions[3];
        var map = ((DenseTensor<float>)output).Buffer.Span;
        var viewBoxes = new List<ViewDetection>();
        foreach (var box in DashboardTextGeometry.Find(map, outputWidth, outputHeight))
        {
            DashboardTextGeometry.Point InView(DashboardTextGeometry.Point point) => new(
                Math.Clamp(Math.Round(point.X * viewWidth / outputWidth), 0, viewWidth - 1),
                Math.Clamp(Math.Round(point.Y * viewHeight / outputHeight), 0, viewHeight - 1));
            var points = new[] { InView(box.TopLeft), InView(box.TopRight), InView(box.BottomRight), InView(box.BottomLeft) }
                .OrderBy(point => point.X).ToArray();
            var leftPair = points[..2].OrderBy(point => point.Y).ToArray();
            var rightPair = points[2..].OrderBy(point => point.Y).ToArray();
            var ordered = new[] { leftPair[0], rightPair[0], rightPair[1], leftPair[1] };
            static double Length(DashboardTextGeometry.Point a, DashboardTextGeometry.Point b) =>
                Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
            if ((int)Length(ordered[0], ordered[1]) <= 3 || (int)Length(ordered[0], ordered[3]) <= 3) continue;
            viewBoxes.Add(new ViewDetection(ordered, viewBoxes.Count, 0));
        }
        // RapidOCR first sorts by top-left y, groups consecutive y values less
        // than ten pixels apart, then sorts each group by top-left x.
        var ySorted = viewBoxes.OrderBy(item => item.Points[0].Y).ToArray();
        var row = 0;
        for (var index = 0; index < ySorted.Length; index++)
        {
            if (index > 0 && ySorted[index].Points[0].Y - ySorted[index - 1].Points[0].Y >= 10) row++;
            ySorted[index] = ySorted[index] with { Row = row };
        }
        foreach (var item in ySorted.OrderBy(item => item.Row).ThenBy(item => item.Points[0].X).ThenBy(item => item.Sequence))
        {
            var points = item.Points;
            var x1 = Math.Clamp((int)(points.Min(point => point.X) / scale) + left, 0, image.Width);
            var x2 = Math.Clamp((int)(points.Max(point => point.X) / scale) + left + 1, 0, image.Width);
            var y1 = Math.Clamp((int)(points.Min(point => point.Y) / scale) + top, 0, image.Height);
            var y2 = Math.Clamp((int)(points.Max(point => point.Y) / scale) + top + 1, 0, image.Height);
            var w = x2 - x1; var h = y2 - y1;
            if (w < Math.Max(8, image.Width * 0.008) || h < Math.Max(4, image.Height * 0.004)
                || (double)w / h is < 0.9 or > 14) continue;
            var candidate = new DashboardTextBox(x1, y1, x2, y2);
            if (!boxes.Any(existing => Overlap(candidate, existing.Box) > 0.7))
                boxes.Add(new Detected(candidate));
        }
    }

    private static double Overlap(DashboardTextBox a, DashboardTextBox b)
    {
        var intersection = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left))
            * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return (double)intersection / Math.Max(1, Math.Min((a.Right - a.Left) * (a.Bottom - a.Top), (b.Right - b.Left) * (b.Bottom - b.Top)));
    }

    // OpenCV 5.1's 8-bit INTER_LINEAR path uses 11-bit interpolation
    // coefficients and a two-stage fixed-point vertical rounding step.
    // The requested fx/fy remain authoritative even when size rounds.
    private static SKBitmap ResizeLinear(SKBitmap source, int left, int top, int sourceWidth, int sourceHeight,
        int width, int height, double scaleX, double scaleY, CancellationToken cancellationToken)
    {
        const int coefficientScale = 2048;
        var result = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        try
        {
        var input = source.GetPixelSpan(); var output = result.GetPixelSpan();
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceY = (float)((y + 0.5) / scaleY - 0.5);
            var y0 = (int)Math.Floor(sourceY); var fy = sourceY - y0;
            var beta0 = (int)Math.Round((1f - fy) * coefficientScale);
            var beta1 = (int)Math.Round(fy * coefficientScale);
            var ya = Math.Clamp(y0, 0, sourceHeight - 1); var yb = Math.Clamp(y0 + 1, 0, sourceHeight - 1);
            for (var x = 0; x < width; x++)
            {
                var sourceX = (float)((x + 0.5) / scaleX - 0.5);
                var x0 = (int)Math.Floor(sourceX); var fx = sourceX - x0;
                var alpha0 = (int)Math.Round((1f - fx) * coefficientScale);
                var alpha1 = (int)Math.Round(fx * coefficientScale);
                var xa = Math.Clamp(x0, 0, sourceWidth - 1); var xb = Math.Clamp(x0 + 1, 0, sourceWidth - 1);
                var a = (top + ya) * source.RowBytes + (left + xa) * 4;
                var b = (top + ya) * source.RowBytes + (left + xb) * 4;
                var c = (top + yb) * source.RowBytes + (left + xa) * 4;
                var d = (top + yb) * source.RowBytes + (left + xb) * 4;
                byte Blend(byte av, byte bv, byte cv, byte dv)
                {
                    var upper = av * alpha0 + bv * alpha1;
                    var lower = cv * alpha0 + dv * alpha1;
                    return (byte)((((beta0 * (upper >> 4)) >> 16) + ((beta1 * (lower >> 4)) >> 16) + 2) >> 2);
                }
                var target = y * result.RowBytes + x * 4;
                output[target] = Blend(input[a], input[b], input[c], input[d]);
                output[target + 1] = Blend(input[a + 1], input[b + 1], input[c + 1], input[d + 1]);
                output[target + 2] = Blend(input[a + 2], input[b + 2], input[c + 2], input[d + 2]);
                output[target + 3] = 255;
            }
        }

        return result;
        }
        catch { result.Dispose(); throw; }
    }

    // The frozen experiment recognizes axis-aligned boxes, not rectified
    // quadrilaterals. Keep the original coordinates and colour-to-grey weights.
    private static GreyCrop PrepareCrop(SKBitmap image, Detected detection, CancellationToken cancellationToken)
    {
        var box = detection.Box;
        var width = box.Right - box.Left; var height = box.Bottom - box.Top;
        var values = new byte[width * height];
        var histogram = new int[256];
        var pixels = image.GetPixelSpan();
        for (var y = 0; y < height; y++)
        {
        cancellationToken.ThrowIfCancellationRequested();
        for (var x = 0; x < width; x++)
        {
            var at = (y + box.Top) * image.RowBytes + (x + box.Left) * 4;
            var value = (byte)((pixels[at] * 4899 + pixels[at + 1] * 9617 + pixels[at + 2] * 1868 + 8192) >> 14);
            values[y * width + x] = value;
            histogram[value]++;
        }
        }

        var low = Percentile(histogram, values.Length, 0.05);
        var high = Percentile(histogram, values.Length, 0.95);
        for (var index = 0; index < values.Length; index++)
            values[index] = (byte)Math.Clamp((values[index] - low) * 255 / Math.Max(high - low, 1), 0, 255);
        return new GreyCrop(box, values, width, height);
    }

    private static double Percentile(int[] histogram, int count, double fraction)
    {
        var position = (count - 1) * fraction;
        var lowerIndex = (int)position; var upperIndex = Math.Min(count - 1, lowerIndex + 1);
        var lower = 0; var upper = 0; var cumulative = 0; var found = false;
        for (var value = 0; value < histogram.Length; value++)
        {
            cumulative += histogram[value];
            if (!found && cumulative > lowerIndex) { lower = value; found = true; }
            if (cumulative > upperIndex) { upper = value; break; }
        }

        return lower + (upper - lower) * (position - lowerIndex);
    }

    private static DenseTensor<float> ImageTensor(SKBitmap image, int width, int height, CancellationToken cancellationToken)
    {
        var tensor = new DenseTensor<float>([1, 3, height, width]);
        var pixels = image.GetPixelSpan();
        var planes = tensor.Buffer.Span;
        var plane = width * height;
        for (var y = 0; y < height; y++)
        {
        cancellationToken.ThrowIfCancellationRequested();
        for (var x = 0; x < width; x++)
        {
            var at = y * image.RowBytes + x * 4;
            var offset = y * width + x;
            planes[offset] = NormalizeDetectorPixel(pixels[at + 2]);
            planes[plane + offset] = NormalizeDetectorPixel(pixels[at + 1]);
            planes[2 * plane + offset] = NormalizeDetectorPixel(pixels[at]);
        }
        }

        return tensor;
    }

    private static float NormalizeDetectorPixel(byte value)
    {
        var scaled = value * (1f / 255f);
        return (float)(((double)scaled - 0.5) / 0.5);
    }

    // Compute the two-stage cubic enlargement and linear reduction on demand,
    // without allocating a bitmap with nine times the source area.
    private static byte SampleTripleLinear(GreyCrop image, int x, int y, int targetWidth, int targetHeight)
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

    private static byte CubicSample(GreyCrop image, int x, int y)
    {
        var sx = (x + 0.5) / 3 - 0.5; var sy = (y + 0.5) / 3 - 0.5;
        var ix = (int)Math.Floor(sx); var iy = (int)Math.Floor(sy);
        double total = 0;
        for (var dy = -1; dy <= 2; dy++)
        for (var dx = -1; dx <= 2; dx++)
        {
            var px = Math.Clamp(ix + dx, 0, image.Width - 1); var py = Math.Clamp(iy + dy, 0, image.Height - 1);
            total += image.Pixels[py * image.Width + px] * CubicWeight(sx - ix - dx) * CubicWeight(sy - iy - dy);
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

    private DashboardTextLine[] RecognizeCrops(List<GreyCrop> crops, CancellationToken cancellationToken)
    {
        var sorted = crops.Select((crop, index) => (Crop: crop, Index: index))
            .OrderBy(crop => (double)crop.Crop.Width / crop.Crop.Height).ToArray();
        var output = new DashboardTextLine?[crops.Count];
        for (var first = 0; first < sorted.Length; first += 6)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = sorted.Skip(first).Take(6).ToArray();
            var ratio = Math.Max(320.0 / 48, batch.Max(crop => (double)crop.Crop.Width / crop.Crop.Height));
            var width = (int)(48 * ratio);
            var tensor = new DenseTensor<float>([batch.Length, 3, 48, width]);
            var input = tensor.Buffer.Span;
            var plane = 48 * width;
            for (var index = 0; index < batch.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var image = batch[index].Crop;
                var resizedWidth = Math.Min(width, (int)Math.Ceiling(48.0 * image.Width / image.Height));
                for (var y = 0; y < 48; y++)
                for (var x = 0; x < resizedWidth; x++)
                {
                    var value = (SampleTripleLinear(image, x, y, resizedWidth, 48) / 255f - 0.5f) / 0.5f;
                    for (var channel = 0; channel < 3; channel++) input[(index * 3 + channel) * plane + y * width + x] = value;
                }
            }

            using var results = recognizer.Run([NamedOnnxValue.CreateFromTensor(recognizer.InputMetadata.Keys.First(), tensor)]);
            var predictions = results[0].AsTensor<float>();
            var predictionData = ((DenseTensor<float>)predictions).Buffer.Span;
            var steps = predictions.Dimensions[1];
            var classes = predictions.Dimensions[2];
            for (var index = 0; index < batch.Length; index++)
            {
                var text = new StringBuilder(); var scores = new List<double>(); var previous = -1;
                for (var step = 0; step < steps; step++)
                {
                    var best = 0; var probability = float.MinValue;
                    var offset = (index * steps + step) * classes;
                    for (var c = 0; c < classes; c++)
                    {
                        var value = predictionData[offset + c];
                        if (value > probability) { probability = value; best = c; }
                    }

                    if (best != 0 && best != previous && best < alphabet.Length)
                    {
                        text.Append(alphabet[best]); scores.Add(Math.Round(probability, 5));
                    }
                    previous = best;
                }

                var confidence = scores.Count == 0 ? 0 : Math.Round(scores.Average(), 3);
                output[batch[index].Index] = new DashboardTextLine(text.ToString(), confidence, batch[index].Crop.Box);
            }
        }

        return output.Where(line => line is not null).Select(line => line!).ToArray();
    }
}
