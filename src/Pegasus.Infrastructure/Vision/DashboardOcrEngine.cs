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
        using var image = SKBitmap.Decode(imageBytes.ToArray());
        if (image is null) return [];
        var boxes = new List<DashboardTextBox>();
        DetectView(image, 0, 0, image.Width, image.Height, 500, boxes);
        DetectView(image, 0, 0, image.Width, image.Height, 900, boxes);
        foreach (var y in new[] { 0.0, 0.4 })
        foreach (var x in new[] { 0.0, 0.4 })
            DetectView(image, (int)(image.Width * x), (int)(image.Height * y),
                (int)(image.Width * (x + 0.6)), (int)(image.Height * (y + 0.6)), 600, boxes);
        var selected = boxes.OrderByDescending(box => (box.Right - box.Left) * (box.Bottom - box.Top)).Take(40).ToArray();
        var crops = new List<(DashboardTextBox Box, SKBitmap Bitmap)>();
        try
        {
            foreach (var box in selected)
            {
                var crop = PrepareCrop(image, box);
                if (crop is not null) crops.Add((box, crop));
            }

            return RecognizeCrops(crops);
        }
        finally
        {
            foreach (var (_, bitmap) in crops) bitmap.Dispose();
        }
    }

    public void Dispose()
    {
        detector.Dispose();
        recognizer.Dispose();
    }

    private void DetectView(SKBitmap image, int left, int top, int right, int bottom, int limit, List<DashboardTextBox> boxes)
    {
        var width = right - left; var height = bottom - top;
        var scale = Math.Min(2.0, (double)limit / Math.Max(width, height));
        var viewWidth = Math.Max(1, (int)Math.Round(width * scale));
        var viewHeight = Math.Max(1, (int)Math.Round(height * scale));
        using var view = CropResize(image, left, top, right, bottom, viewWidth, viewHeight);
        var targetWidth = (int)Math.Round((double)viewWidth / 32) * 32;
        var targetHeight = (int)Math.Round((double)viewHeight / 32) * 32;
        if (targetWidth <= 0 || targetHeight <= 0) return;
        using var resized = view.Resize(new SKImageInfo(targetWidth, targetHeight), new SKSamplingOptions(SKFilterMode.Linear));
        if (resized is null) return;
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
            if (!boxes.Any(existing => Overlap(candidate, existing) > 0.7)) boxes.Add(candidate);
        }
    }

    private static double Overlap(DashboardTextBox a, DashboardTextBox b)
    {
        var intersection = Math.Max(0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left))
            * Math.Max(0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return (double)intersection / Math.Max(1, Math.Min((a.Right - a.Left) * (a.Bottom - a.Top), (b.Right - b.Left) * (b.Bottom - b.Top)));
    }

    private static SKBitmap CropResize(SKBitmap source, int left, int top, int right, int bottom, int width, int height)
    {
        var result = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(result);
        canvas.DrawBitmap(source, new SKRect(left, top, right, bottom), new SKRect(0, 0, width, height));
        return result;
    }

    private static SKBitmap? PrepareCrop(SKBitmap image, DashboardTextBox box)
    {
        var width = box.Right - box.Left; var height = box.Bottom - box.Top;
        using var grey = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        var values = new byte[width * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var p = image.GetPixel(x + box.Left, y + box.Top);
            values[y * width + x] = (byte)Math.Clamp((int)Math.Round(0.299 * p.Red + 0.587 * p.Green + 0.114 * p.Blue), 0, 255);
        }

        var ordered = values.Order().ToArray();
        var low = Percentile(ordered, 0.05); var high = Percentile(ordered, 0.95);
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var value = (byte)Math.Clamp((values[y * width + x] - low) * 255 / Math.Max(high - low, 1), 0, 255);
            grey.SetPixel(x, y, new SKColor(value, value, value));
        }

        return grey.Resize(new SKImageInfo(width * 3, height * 3), new SKSamplingOptions(SKCubicResampler.Mitchell));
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

    private IReadOnlyList<DashboardTextLine> RecognizeCrops(List<(DashboardTextBox Box, SKBitmap Bitmap)> crops)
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
                using var resized = image.Resize(new SKImageInfo(resizedWidth, 48), new SKSamplingOptions(SKFilterMode.Linear));
                if (resized is null) continue;
                for (var y = 0; y < 48; y++)
                for (var x = 0; x < resizedWidth; x++)
                {
                    var pixel = resized.GetPixel(x, y); var value = (pixel.Red / 255f - 0.5f) / 0.5f;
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
