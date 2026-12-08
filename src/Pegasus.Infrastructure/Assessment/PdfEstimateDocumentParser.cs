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
        var (rows, glass, pdfWords) = ReadRows(content);
        return glass
            ? GlassEstimatePdfParser.Parse(rows, PartsColumnSplitter(pdfWords))
            : AudatexEstimatePdfParser.Parse(rows);
    }

    /// <summary>
    /// A Glass's calculation sheet read whole, with what it prints about its
    /// vehicle; any other PDF is refused. This is how a Glass's session reads
    /// the sheet it fetched from the estimator.
    /// </summary>
    internal static GlassEstimateExport ReadGlassSheet(ReadOnlyMemory<byte> content)
    {
        var (rows, glass, pdfWords) = ReadRows(content);
        return glass
            ? GlassEstimatePdfParser.Read(rows, PartsColumnSplitter(pdfWords))
            : throw new EstimateParseRejectedException(NotOneProvider);
    }

    /// <summary>Default visual rows before any Glass-specific parts-column split (identical to dev).</summary>
    internal static (List<VisualRow> Rows, bool Glass) ExtractRows(ReadOnlyMemory<byte> content)
    {
        var (rows, glass, _) = ReadRows(content);
        return (rows, glass);
    }

    /// <summary>The PDF's words as visual rows, and whether its one provider is Glass's.</summary>
    private static (List<VisualRow> Rows, bool Glass, Dictionary<(int Page, double Y), List<Word>> PdfWords) ReadRows(
        ReadOnlyMemory<byte> content)
    {
        List<VisualRow> rows = [];
        Dictionary<(int Page, double Y), List<Word>> pdfWords = [];
        try
        {
            using var document = PdfDocument.Open(content);
            foreach (var page in document.GetPages())
            {
                var words = page.GetWords().Select(word =>
                    (Y: word.BoundingBox.Bottom, Raw: word, Word: new PlacedWord(word.BoundingBox.Left, word.Text)));
                foreach (var group in words.GroupBy(word => Math.Round(word.Y, 1)).OrderByDescending(group => group.Key))
                {
                    var ordered = group.OrderBy(word => word.Word.X).ToArray();
                    var placed = ordered.Select(word => word.Word).ToArray();
                    rows.Add(new(page.Number, group.Key, placed, string.Join(' ', placed.Select(word => word.Text))));
                    pdfWords[(page.Number, group.Key)] = ordered.Select(word => word.Raw).ToList();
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
        return (rows, glass, pdfWords);
    }

    /// <summary>
    /// Glass's calculation sheets print <c>Glass's Information Services</c>; a
    /// third-party print substitutes a backtick for the apostrophe.
    /// </summary>
    private static bool IsGlassProvider(string text) =>
        text is "Glass's Information Services" or "Glass`s Information Services";

    /// <summary>The narrowest gap, in points, that separates two columns' words.</summary>
    private const double MinimumColumnGap = 1.0;

    /// <summary>
    /// How far before the column's own start a letter may begin and still be
    /// in it: the heading and the number are printed at the same x, and the
    /// two are compared as computed positions.
    /// </summary>
    private const double ColumnStartTolerance = 0.05;

    private static Func<VisualRow, double, VisualRow> PartsColumnSplitter(
        Dictionary<(int Page, double Y), List<Word>> pdfWords) =>
        (row, columnX) => SplitRowAtColumnGap(pdfWords, row, columnX);

    /// <summary>
    /// Splits only a Glass parts-table row whose PdfPig word crossed from the
    /// description column into the parts-table number column (<paramref name="columnX"/>)
    /// across a real horizontal gap (QDOS26225-p's <c>Kit</c>/<c>KET</c> gap of 1.93 pt).
    /// Headers, provider lines, totals and non-Glass estimates never enter here.
    /// </summary>
    private static VisualRow SplitRowAtColumnGap(
        Dictionary<(int Page, double Y), List<Word>> pdfWords,
        VisualRow row,
        double columnX)
    {
        if (!pdfWords.TryGetValue((row.Page, row.Y), out var rawWords))
        {
            return row;
        }

        List<Word>? gapWords = null;
        foreach (var word in rawWords)
        {
            if (HasColumnGap(word, columnX))
            {
                (gapWords ??= []).Add(word);
            }
        }

        if (gapWords is null)
        {
            return row;
        }

        List<PlacedWord> updated = [];
        foreach (var placed in row.Words)
        {
            var matchIndex = gapWords.FindIndex(word =>
                Math.Abs(word.BoundingBox.Left - placed.X) < 1e-9 && word.Text == placed.Text);
            if (matchIndex >= 0)
            {
                AppendSplitWord(gapWords[matchIndex], columnX, updated);
                gapWords.RemoveAt(matchIndex);
            }
            else
            {
                updated.Add(placed);
            }
        }

        var ordered = updated.OrderBy(word => word.X).ToArray();
        return row with
        {
            Words = ordered,
            JoinedText = string.Join(' ', ordered.Select(word => word.Text))
        };
    }

    private static bool HasColumnGap(Word word, double columnX)
    {
        var letters = word.Letters;
        for (var index = 1; index < letters.Count; index++)
        {
            if (IsColumnGap(letters[index - 1], letters[index], columnX))
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendSplitWord(Word word, double columnX, List<PlacedWord> target)
    {
        var letters = word.Letters;
        if (letters.Count < 2)
        {
            target.Add(new(word.BoundingBox.Left, word.Text));
            return;
        }

        var start = 0;
        for (var index = 1; index < letters.Count; index++)
        {
            if (IsColumnGap(letters[index - 1], letters[index], columnX))
            {
                target.Add(FromLetters(letters, start, index));
                start = index;
            }
        }

        if (start == 0)
        {
            target.Add(new(word.BoundingBox.Left, word.Text));
            return;
        }

        target.Add(FromLetters(letters, start, letters.Count));
    }

    /// <summary>
    /// The gap is measured on the baseline, where each letter starts and
    /// ends, never on the letter's box: Glass's sheets embed a font whose
    /// every glyph reports the font's whole box (QDOS26225-p's <c>t</c> of
    /// <c>Kit</c> ends at 203.068 on the baseline while its box runs to
    /// 213.229, past the column), so the boxes of neighbouring letters
    /// overlap and show no gap at all.
    /// </summary>
    private static bool IsColumnGap(Letter previous, Letter current, double columnX) =>
        IsColumnGap(previous.EndBaseLine.X, current.StartBaseLine.X, columnX);

    /// <summary>
    /// Whether a letter ending at <paramref name="previousEnd"/> and the next
    /// starting at <paramref name="currentStart"/> stand either side of the
    /// column at <paramref name="columnX"/> with a real gap between them.
    /// </summary>
    internal static bool IsColumnGap(double previousEnd, double currentStart, double columnX) =>
        previousEnd < columnX
        && currentStart >= columnX - ColumnStartTolerance
        && currentStart - previousEnd >= MinimumColumnGap;

    private static PlacedWord FromLetters(IReadOnlyList<Letter> letters, int start, int end)
    {
        var builder = new StringBuilder(end - start);
        for (var index = start; index < end; index++)
        {
            builder.Append(letters[index].Value);
        }

        // Placed where the letter starts on the baseline, as a whole word is.
        return new(letters[start].StartBaseLine.X, builder.ToString());
    }

    internal sealed record PlacedWord(double X, string Text);
    internal sealed record VisualRow(int Page, double Y, IReadOnlyList<PlacedWord> Words, string JoinedText);
}
