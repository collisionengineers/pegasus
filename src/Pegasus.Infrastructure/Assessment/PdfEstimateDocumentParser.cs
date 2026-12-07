using System.Text;
using Pegasus.Core.Assessment;
using Pegasus.Infrastructure.Glass;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace Pegasus.Infrastructure.Assessment;

/// <summary>The single PDF container; providers are identified only from readable content.</summary>
public sealed class PdfEstimateDocumentParser : IEstimateDocumentParser
{
    private const string NotOneProvider = "The PDF does not identify exactly one supported estimate provider.";

    public IReadOnlyList<string> FileExtensions { get; } = [".pdf"];

    public bool CanParse(string fileName, string mediaType) =>
        string.Equals(Path.GetExtension(fileName), ".pdf", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase);

    public ParsedEstimate Parse(ReadOnlyMemory<byte> content)
    {
        var (rows, glass) = Rows(content);
        return glass ? GlassEstimatePdfParser.Parse(rows) : AudatexEstimatePdfParser.Parse(rows);
    }

    /// <summary>
    /// A Glass's calculation sheet read whole, with what it prints about its
    /// vehicle; any other PDF is refused. This is how a Glass's session reads
    /// the sheet it fetched from the estimator.
    /// </summary>
    internal static GlassEstimateExport ReadGlassSheet(ReadOnlyMemory<byte> content)
    {
        var (rows, glass) = Rows(content);
        return glass
            ? GlassEstimatePdfParser.Read(rows)
            : throw new EstimateParseRejectedException(NotOneProvider);
    }

    /// <summary>The PDF's words as visual rows, and whether its one provider is Glass's.</summary>
    private static (List<VisualRow> Rows, bool Glass) Rows(ReadOnlyMemory<byte> content)
    {
        List<VisualRow> rows = [];
        try
        {
            using var document = PdfDocument.Open(content);
            foreach (var page in document.GetPages())
            {
                var words = page.GetWords().SelectMany(word =>
                    PlaceWords(word).Select(placed => (Y: word.BoundingBox.Bottom, Word: placed)));
                foreach (var group in words.GroupBy(word => Math.Round(word.Y, 1)).OrderByDescending(group => group.Key))
                {
                    var placed = group.Select(word => word.Word).OrderBy(word => word.X).ToArray();
                    rows.Add(new(page.Number, group.Key, placed, string.Join(' ', placed.Select(word => word.Text))));
                }
            }
        }
        catch (EstimateParseRejectedException) { throw; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new EstimateParseRejectedException("The file could not be read as a PDF, so nothing was imported.");
        }

        var glass = rows.Any(row => IsGlassProvider(row.JoinedText));
        var audatex = rows.Any(row => row.JoinedText.StartsWith("Audatex System", StringComparison.Ordinal));
        if (glass == audatex)
            throw new EstimateParseRejectedException(NotOneProvider);
        return (rows, glass);
    }

    /// <summary>
    /// Glass's calculation sheets print <c>Glass's Information Services</c>; a
    /// third-party print substitutes a backtick for the apostrophe.
    /// </summary>
    private static bool IsGlassProvider(string text) =>
        text is "Glass's Information Services" or "Glass`s Information Services";

    private static IEnumerable<PlacedWord> PlaceWords(Word word)
    {
        // QDOS26225-p prints "Kit" ending at x=203.07 and Glass's code "KET"
        // starting at the number column (x=205.00), a 1.93 pt gap narrower
        // than PdfPig's default word threshold. Split only at a horizontal
        // letter-box gap entering column >= 200 so separated column codes
        // land in the number column without guessing suffixes inside a word.
        var letters = word.Letters;
        if (letters.Count < 2)
        {
            yield return new(word.BoundingBox.Left, word.Text);
            yield break;
        }

        var start = 0;
        for (var index = 1; index < letters.Count; index++)
        {
            var previous = letters[index - 1].BoundingBox;
            var current = letters[index].BoundingBox;
            if (previous.Right < 205
                && current.Left >= 200
                && current.Left - previous.Right >= 1.0)
            {
                yield return FromLetters(letters, start, index);
                start = index;
            }
        }

        if (start == 0)
        {
            yield return new(word.BoundingBox.Left, word.Text);
            yield break;
        }

        yield return FromLetters(letters, start, letters.Count);
    }

    private static PlacedWord FromLetters(IReadOnlyList<Letter> letters, int start, int end)
    {
        var builder = new StringBuilder(end - start);
        for (var index = start; index < end; index++)
        {
            builder.Append(letters[index].Value);
        }

        return new(letters[start].BoundingBox.Left, builder.ToString());
    }

    internal sealed record PlacedWord(double X, string Text);
    internal sealed record VisualRow(int Page, double Y, IReadOnlyList<PlacedWord> Words, string JoinedText);
}
