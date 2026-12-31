using System.Diagnostics.CodeAnalysis;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Reports;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Tokens;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// The pictures a PDF stores as a stack of strips. "Microsoft: Print To PDF"
/// writes one photograph as many image objects, each a band of its rows, and
/// no band is a photograph by itself. The strips are joined before anything
/// judges the page's images, so a joined picture is read, limited, classified
/// and filed exactly as if the PDF had stored it whole.
/// </summary>
public sealed partial class MimeKitPdfPigOpenXmlIntakeSourceReader
{
    /// <summary>
    /// The rounding, in points, of the numbers that place a strip: "Microsoft:
    /// Print To PDF" places on a grid of 600 dots an inch. Separate
    /// photographs that same printer stacked in one column stood 0.96 points
    /// apart, eight times as far.
    /// </summary>
    private const double StripPlacementRounding = 72d / 600;

    /// <summary>
    /// The page's images with each stack of strips replaced, where its first
    /// strip stood, by the one picture it makes. An image that is no strip
    /// stands as it is, and so do all the images of a stack that cannot be
    /// read whole, or that is photographs joining would lose. When the time
    /// for joining runs out, the stacks not yet joined stand as strips.
    /// </summary>
    private static IPdfImage[] JoinStrips(
        IPdfImage[] images,
        Dictionary<string, PdfImageConversion> conversions,
        PdfLimitState limits,
        string sourceLabel,
        ReadAccumulator result,
        CancellationToken cancellationToken)
    {
        var next = StripBelowEach(images);
        if (next.Count == 0)
        {
            return images;
        }

        var continued = next.Values.ToHashSet();
        var joined = new Dictionary<int, IPdfImage>();
        var replaced = new HashSet<int>();
        var bytesLeft = limits.RemainingExtractedImageBytes;
        foreach (var first in next.Keys.Where(index => !continued.Contains(index)))
        {
            var stack = new List<int> { first };
            while (next.TryGetValue(stack[^1], out var below))
            {
                stack.Add(below);
            }

            var picture = JoinedPicture(
                [.. stack.Select(index => images[index])],
                conversions,
                bytesLeft,
                () => limits.TryTakeTimeToJoin(sourceLabel, result),
                cancellationToken);
            if (picture is not null)
            {
                bytesLeft -= picture.RawMemory.Length;
                joined.Add(stack.Min(), picture);
                replaced.UnionWith(stack);
            }

            if (limits.ImagesStopped)
            {
                break;
            }
        }

        return
        [
            .. images
                .Select((image, index) => joined.GetValueOrDefault(index) ?? (replaced.Contains(index) ? null : image))
                .OfType<IPdfImage>()
        ];
    }

    /// <summary>
    /// For each strip, the one that continues it. Two images that could both
    /// continue a strip, or one that could continue two, are not certainly
    /// one picture, so neither pair is taken.
    /// </summary>
    private static Dictionary<int, int> StripBelowEach(IPdfImage[] images)
    {
        var pairs = new List<(int Above, int Below)>();
        for (var above = 0; above < images.Length; above++)
        {
            for (var below = 0; below < images.Length; below++)
            {
                if (above != below && Continues(images[above], images[below]))
                {
                    pairs.Add((above, below));
                }
            }
        }

        var belows = pairs.ToLookup(pair => pair.Above);
        var aboves = pairs.ToLookup(pair => pair.Below);
        return pairs
            .Where(pair => belows[pair.Above].Count() == 1 && aboves[pair.Below].Count() == 1)
            .ToDictionary(pair => pair.Above, pair => pair.Below);
    }

    /// <summary>
    /// Whether one image carries on the rows of another: the same width in
    /// pixels, colour space and bit depth, its rows running the same way, and
    /// its top edge on the other's bottom edge from corner to corner. The
    /// edges meet, or lie over each other by the one row of pixels the printer
    /// writes into both strips; a gap is never bridged.
    /// </summary>
    private static bool Continues(IPdfImage above, IPdfImage below)
    {
        if (above.WidthInSamples != below.WidthInSamples
            || above.BitsPerComponent != below.BitsPerComponent
            || above.IsImageMask
            || below.IsImageMask
            || above.MaskImage is not null
            || below.MaskImage is not null
            || above.ColorSpaceDetails is not { } aboveColours
            || below.ColorSpaceDetails is not { } belowColours
            || aboveColours.Type != belowColours.Type
            || aboveColours.BaseType != belowColours.BaseType
            || above.HeightInSamples <= 0
            || above.BoundingBox.Height <= 0)
        {
            return false;
        }

        var (upper, lower) = (above.BoundingBox, below.BoundingBox);
        var furthestOver = -(RowHeight(above) + StripPlacementRounding);
        return Meet(upper.BottomLeft, lower.TopLeft)
            && Meet(upper.BottomRight, lower.TopRight)
            && Offset(upper, lower.TopLeft, lower.BottomLeft).Down > 0;

        bool Meet(PdfPoint edge, PdfPoint next)
        {
            var (down, across) = Offset(upper, edge, next);
            return down >= furthestOver
                && down <= StripPlacementRounding
                && Math.Abs(across) <= StripPlacementRounding;
        }
    }

    /// <summary>The height on the page of one row of an image's pixels.</summary>
    private static double RowHeight(IPdfImage image) => image.BoundingBox.Height / image.HeightInSamples;

    /// <summary>
    /// How far one point lies from another down and across a picture's own
    /// rows, so a picture turned on its page is measured as an upright one.
    /// </summary>
    private static (double Down, double Across) Offset(PdfRectangle picture, PdfPoint from, PdfPoint to)
    {
        var downX = (picture.BottomLeft.X - picture.TopLeft.X) / picture.Height;
        var downY = (picture.BottomLeft.Y - picture.TopLeft.Y) / picture.Height;
        var (x, y) = (to.X - from.X, to.Y - from.Y);
        return ((x * downX) + (y * downY), (x * downY) - (y * downX));
    }

    /// <summary>
    /// The row of the joined picture each strip starts at. A row the page lays
    /// over the strip above is the same row written twice, and counts once.
    /// The printer repeats a row at every joint or at none, so the whole stack
    /// answers together: the rounding of one joint can be half a row, and
    /// would give the same photograph another height at another place.
    /// </summary>
    private static long[] FirstRows(IPdfImage[] strips)
    {
        var over = 0d;
        var rowHeights = 0d;
        for (var index = 1; index < strips.Length; index++)
        {
            var above = strips[index - 1];
            var upper = above.BoundingBox;
            over -= Offset(upper, upper.BottomLeft, strips[index].BoundingBox.TopLeft).Down;
            rowHeights += RowHeight(above);
        }

        var repeated = over > rowHeights / 2 ? 1 : 0;
        var firstRows = new long[strips.Length];
        for (var index = 1; index < strips.Length; index++)
        {
            firstRows[index] = firstRows[index - 1] + strips[index - 1].HeightInSamples - repeated;
        }

        return firstRows;
    }

    /// <summary>
    /// The picture a stack of strips makes, as a JPEG at the quality a page
    /// drawn by the reader is kept at, or null when a strip cannot be read at
    /// its declared size. A picture over the bound on one picture is never
    /// decoded: it is handed on without its bytes, for that bound to refuse.
    /// Images that are each photograph-shaped are not joined into a picture
    /// that is not, or that is over that bound or the image bytes left: they
    /// are photographs stacked edge to edge, and joining would lose them.
    /// Nothing is joined either once <paramref name="hasTime"/> says no; it is
    /// asked before each strip and before the picture is encoded.
    /// The strips read before one could not be are left in the shared
    /// conversions, because reading an image twice may convert PdfPig's own
    /// memory twice.
    /// </summary>
    private static JoinedPdfImage? JoinedPicture(
        IPdfImage[] strips,
        Dictionary<string, PdfImageConversion> conversions,
        long bytesLeft,
        Func<bool> hasTime,
        CancellationToken cancellationToken)
    {
        var width = strips[0].WidthInSamples;
        var firstRows = FirstRows(strips);
        var rows = firstRows[^1] + strips[^1].HeightInSamples;
        var bounds = new PdfRectangle(
            strips[0].BoundingBox.TopLeft,
            strips[0].BoundingBox.TopRight,
            strips[^1].BoundingBox.BottomLeft,
            strips[^1].BoundingBox.BottomRight);
        if (rows > int.MaxValue)
        {
            return null;
        }

        var height = (int)rows;
        var overPictureBound = width * rows > MaximumPdfImagePixelsPerPicture;
        var arePhotographs = strips.All(strip =>
            InstructionEvidenceImages.IsPhotographShaped(strip.WidthInSamples, strip.HeightInSamples));
        if (arePhotographs && (overPictureBound || !InstructionEvidenceImages.IsPhotographShaped(width, height)))
        {
            return null;
        }

        if (overPictureBound)
        {
            return new(strips[0], height, bounds, []);
        }

        var reads = new Dictionary<string, PdfImageConversion>(StringComparer.Ordinal);
        try
        {
            using var picture = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(picture);
            foreach (var (strip, firstRow) in strips.Zip(firstRows))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!hasTime() || !TryReadPdfImageOnce(strip, ImageObjectKey(strip), reads, out var bytes, out _, out _))
                {
                    return Unjoined();
                }

                using var data = SKData.CreateCopy(bytes.Span);
                using var codec = SKCodec.Create(data);
                if (codec is null || codec.Info.Width != width || codec.Info.Height != strip.HeightInSamples)
                {
                    return Unjoined();
                }

                using var decoded = SKBitmap.Decode(codec);
                if (decoded is null)
                {
                    return Unjoined();
                }

                canvas.DrawBitmap(decoded, 0, firstRow);
            }

            if (!hasTime())
            {
                return Unjoined();
            }

            canvas.Flush();
            using var jpeg = picture.Encode(SKEncodedImageFormat.Jpeg, ReportPhotoPreparation.PhotoJpegQuality);
            return jpeg is null || (arePhotographs && jpeg.Size > bytesLeft)
                ? Unjoined()
                : new JoinedPdfImage(strips[0], height, bounds, jpeg.ToArray());
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
        {
            return Unjoined();
        }

        // The strips stand as they are, and each is reported on its own.
        JoinedPdfImage? Unjoined()
        {
            foreach (var (key, read) in reads)
            {
                conversions.TryAdd(key, read);
            }

            return null;
        }
    }

    /// <summary>
    /// A picture joined from strips, in the shape of any other image on the
    /// page: its stream is the joined JPEG, and what the strips share is read
    /// from the first of them.
    /// </summary>
    private sealed class JoinedPdfImage(IPdfImage first, int height, PdfRectangle bounds, byte[] jpeg) : IPdfImage
    {
        public PdfRectangle BoundingBox => bounds;

        public PdfRectangle Bounds => bounds;

        public int WidthInSamples => first.WidthInSamples;

        public int HeightInSamples => height;

        public int BitsPerComponent => first.BitsPerComponent;

        public Memory<byte> RawMemory => jpeg;

        public Span<byte> RawBytes => jpeg;

        public RenderingIntent RenderingIntent => first.RenderingIntent;

        public bool IsImageMask => false;

        public IReadOnlyList<double> Decode => first.Decode;

        public bool Interpolate => first.Interpolate;

        public bool IsInlineImage => first.IsInlineImage;

        public DictionaryToken ImageDictionary => first.ImageDictionary;

        public ColorSpaceDetails? ColorSpaceDetails => first.ColorSpaceDetails;

        public IPdfImage? MaskImage => null;

        public bool TryGetBytesAsMemory(out Memory<byte> memory)
        {
            memory = default;
            return false;
        }

        public bool TryGetPng([NotNullWhen(true)] out byte[]? bytes)
        {
            bytes = null;
            return false;
        }
    }
}
