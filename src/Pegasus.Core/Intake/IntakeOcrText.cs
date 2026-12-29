using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pegasus.Core.Intake;

/// <summary>
/// Turns a completed OCR result into readable source text in the reader's own
/// shape, so every reader of an <see cref="IntakeSourceReadResult"/> — the
/// instruction reader and the third-party report reader alike — reads an OCR
/// page exactly as it reads an embedded-text page: by the document's label and
/// the page number. The OCR provenance (response hash, lines, tables) travels
/// in the locator, never in the label, so a page number is a page number
/// whoever read it.
/// </summary>
public static class IntakeOcrText
{
    /// <summary>The locator role that marks a fragment as OCR output rather than embedded text.</summary>
    public const string DocumentRole = "ocr";

    /// <summary>The reader's issue for a page that needs OCR.</summary>
    public const string ScannedPageIssueCode = "scanned-pdf-page";

    /// <summary>
    /// The confidence a word must reach to be part of a field's value. Below
    /// it, or with no confidence stated, OCR was unsure of the word, and a
    /// value that needs it is not read: the field is empty, as it is in a
    /// readable letter that does not state it.
    /// </summary>
    public const double MinimumWordConfidence = 0.80;

    /// <summary>
    /// What stands for an unsure word in text searched for names: a letter no
    /// name is written with, so the words on either side of it never close up
    /// into a name, whatever spaces and punctuation the search ignores.
    /// </summary>
    private const string UnsureWordMark = "\u16A0";

    private static readonly JsonSerializerOptions ProvenanceJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>The reader key an OCR reading is recorded under: the provider and its model.</summary>
    public static string ReaderKey(IntakeOcrResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return $"{result.Provider}/{result.ModelId}";
    }

    /// <summary>
    /// One document's OCR output alone: the read result a reader sees when the
    /// document is read from its OCR text and nothing else.
    /// </summary>
    /// <param name="documentLabel">
    /// The reader's label for the document (<c>uploaded report.pdf</c>, or
    /// <c>uploaded mail.eml, attachment 2: report.pdf</c>), so each page's label
    /// is <c>{documentLabel}, page N</c>.
    /// </param>
    public static IntakeSourceReadResult ReadResult(
        string documentLabel,
        string sourceSha256,
        IntakeOcrResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new(
            IntakeSourceReadStatus.Readable,
            Fragments(documentLabel, sourceSha256, result),
            [],
            [],
            false,
            ReaderKey: ReaderKey(result),
            ReaderVersion: result.ApiVersion);
    }

    /// <summary>
    /// One fragment per OCR page that holds text, in page order. A blank page is
    /// a page with nothing on it, not a failure, so it yields no fragment.
    /// </summary>
    public static IReadOnlyList<IntakeContentFragment> Fragments(
        string documentLabel,
        string sourceSha256,
        IntakeOcrResult result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentLabel);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSha256);
        ArgumentNullException.ThrowIfNull(result);
        var responseSha = result.ResponseSha256
            ?? throw new ArgumentException("A completed OCR result carries its response hash.", nameof(result));
        return result.PageResults
            .Where(page => !string.IsNullOrWhiteSpace(page.Text))
            .OrderBy(page => page.Number)
            // Only a PDF page is ever sent to OCR, so its text is PDF content
            // like the embedded text of the page beside it.
            .Select(page => new IntakeContentFragment(
                IntakeEvidenceSource.PdfContent,
                $"{documentLabel}, page {page.Number}",
                page.Text,
                new(
                    IntakeLocatorKind.Page,
                    Page: page.Number,
                    Region: JsonSerializer.Serialize(
                        new OcrPageProvenance(page.Lines, page.Tables, responseSha),
                        ProvenanceJsonOptions),
                    Sha256: sourceSha256,
                    DocumentRole: DocumentRole)))
            .ToArray();
    }

    /// <summary>
    /// The ordinary reading of a whole source with one document's qualified
    /// pages replaced by their OCR text. Everything else — the e-mail body, the
    /// readable attachments, the document's own readable pages — stays as the
    /// reader produced it. The document's qualified pages leave the OCR
    /// candidates; whatever still needs OCR keeps the result marked. Once
    /// nothing does, no page is reported as a scan that needs review. A
    /// document OCR read text from is a readable document.
    /// </summary>
    public static IntakeSourceReadResult Merge(
        IntakeSourceReadResult ordinary,
        string documentLabel,
        string sourceSha256,
        IReadOnlyCollection<int> qualifiedPages,
        IntakeOcrResult result)
    {
        ArgumentNullException.ThrowIfNull(ordinary);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentLabel);
        ArgumentNullException.ThrowIfNull(qualifiedPages);
        var qualified = qualifiedPages.ToHashSet();
        var pagePrefix = documentLabel + ",";
        var readable = ordinary.Content
            .Where(fragment =>
                !fragment.SourceLabel.StartsWith(pagePrefix, StringComparison.Ordinal)
                || fragment.Locator?.Page is not { } page
                || !qualified.Contains(page))
            .ToArray();
        var remaining = ordinary.ScannedPdfPages
            .Where(candidate =>
                !string.Equals(candidate.SourceLabel, documentLabel, StringComparison.Ordinal)
                || !qualified.Contains(candidate.PageNumber))
            .ToArray();
        var pages = Fragments(documentLabel, sourceSha256, result);
        return ordinary with
        {
            Pdfs = pages.Count == 0
                ? ordinary.Pdfs
                : [.. ordinary.PdfReadings.Select(pdf =>
                    string.Equals(pdf.SourceLabel, documentLabel, StringComparison.Ordinal)
                        ? pdf with { HasTextLayer = true }
                        : pdf)],
            Issues = remaining.Length > 0
                ? ordinary.Issues
                : [.. ordinary.Issues.Where(issue => issue.Code != ScannedPageIssueCode)],
            Content = [.. readable, .. pages],
            RequiresOcr = remaining.Length > 0,
            OcrCandidates = remaining
        };
    }

    /// <summary>
    /// The content with each OCR page followed by the cells of its tables, for
    /// a letter whose values can only be told apart by the cell they stand in.
    /// A cell is placed as the Word reader places it: by its table, its row and
    /// its place among the row's cells. It keeps its page's words, so
    /// <see cref="IsSure"/> holds for its text as for the page's.
    /// </summary>
    internal static IReadOnlyList<IntakeContentFragment> WithTableCells(
        IReadOnlyList<IntakeContentFragment> content) =>
        [.. content.SelectMany(fragment => TableCells(fragment).Prepend(fragment))];

    private static IEnumerable<IntakeContentFragment> TableCells(IntakeContentFragment fragment)
    {
        if (!IsOcr(fragment.Locator)
            || fragment.Locator is not { Kind: IntakeLocatorKind.Page, Region: { } region } locator)
        {
            yield break;
        }

        foreach (var table in Provenance(region).Tables)
        {
            foreach (var row in table.Cells.GroupBy(cell => cell.Row).OrderBy(cells => cells.Key))
            {
                var place = 0;
                var nextColumn = 1;
                foreach (var cell in row.OrderBy(cell => cell.Column))
                {
                    // A column no cell of this row starts in belongs to a cell
                    // running down from the row above, which has a place here too.
                    place += cell.Column - nextColumn + 1;
                    nextColumn = cell.Column + cell.ColumnSpan;
                    if (string.IsNullOrWhiteSpace(cell.Text))
                    {
                        continue;
                    }

                    yield return fragment with
                    {
                        SourceLabel = $"{fragment.SourceLabel}, table {table.Ordinal} row {cell.Row} column {place}",
                        Text = cell.Text,
                        Locator = locator with
                        {
                            Kind = IntakeLocatorKind.TableCell,
                            Table = table.Ordinal,
                            Row = cell.Row,
                            Column = place
                        }
                    };
                }
            }
        }
    }

    /// <summary>
    /// The place of a value that stands on these pages, one after the other: its
    /// first page, carrying the words of all of them, so
    /// <see cref="IsSure"/> judges each word of the value as its own page
    /// printed it. Pass only the pages the value stands on.
    /// </summary>
    internal static IntakeContentFragment Across(IReadOnlyList<IntakeContentFragment> pages)
    {
        var first = pages[0];
        if (pages.Count == 1
            || pages.FirstOrDefault(page => IsOcr(page.Locator) && page.Locator!.Region is not null) is not { } scanned)
        {
            return first;
        }

        return first with
        {
            Locator = (first.Locator ?? scanned.Locator!) with
            {
                DocumentRole = DocumentRole,
                Region = JsonSerializer.Serialize(
                    new OcrPageProvenance(
                        [.. pages.SelectMany(PageLines)],
                        [],
                        Provenance(scanned.Locator!.Region!).ResponseSha256),
                    ProvenanceJsonOptions)
            }
        };
    }

    /// <summary>
    /// The page without the words of its first <paramref name="count"/> lines,
    /// for a reader that leaves those lines out of the page's text. A line of an
    /// OCR page's text is a line OCR read, in the same order. Every other word
    /// stays; a page that was not read by OCR is unchanged.
    /// </summary>
    internal static IntakeContentFragment WithoutOpeningLines(IntakeContentFragment page, int count)
    {
        if (!IsOcr(page.Locator) || page.Locator is not { Region: { } region } locator)
        {
            return page;
        }

        var provenance = Provenance(region);
        return page with
        {
            Locator = locator with
            {
                Region = JsonSerializer.Serialize(
                    provenance with { Lines = [.. provenance.Lines.Skip(count)] },
                    ProvenanceJsonOptions)
            }
        };
    }

    /// <summary>A page's lines and words; every word of a page that was not read by OCR is sure.</summary>
    private static IReadOnlyList<IntakeOcrLine> PageLines(IntakeContentFragment page) =>
        IsOcr(page.Locator) && page.Locator!.Region is { } region
            ? Provenance(region).Lines
            : [new(page.Text, null, [new(page.Text, 1, null)])];

    /// <summary>
    /// Text that holds this result's pages, with every word OCR was unsure of
    /// left out of them, for a rule that looks for a name in the text.
    /// </summary>
    public static string WithoutUnsureWords(string text, IntakeOcrResult result)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(result);
        foreach (var page in result.PageResults)
        {
            var printed = page.Text.Trim();
            if (printed.Length > 0 && page.Lines.SelectMany(line => line.Words).Any(word => !IsSure(word)))
            {
                text = text.Replace(
                    printed,
                    string.Join('\n', page.Lines.Select(line => string.Join(
                        ' ', line.Words.Select(word => IsSure(word) ? word.Text : UnsureWordMark)))),
                    StringComparison.Ordinal);
            }
        }

        return text;
    }

    private static bool IsSure(IntakeOcrWord word) => word.Confidence >= MinimumWordConfidence;

    /// <summary>The fragment's locator when it is an OCR page, for text rewritten from that page; otherwise null.</summary>
    internal static IntakeSourceLocator? OcrLocator(IntakeContentFragment fragment) =>
        IsOcr(fragment.Locator) ? fragment.Locator : null;

    /// <summary>
    /// The candidate a reader may use: any value from embedded text as it is,
    /// and a value from an OCR page only when <see cref="IsSure"/>. Null
    /// otherwise. The accepted candidate names its page and leaves the page's
    /// words behind; the OCR operation retains them.
    /// </summary>
    internal static InstructionFieldCandidate? Accepted(InstructionFieldCandidate candidate)
    {
        if (!IsOcr(candidate.Locator))
        {
            return candidate;
        }

        return IsSure(candidate.Locator, candidate.Value)
            ? candidate with { Locator = candidate.Locator! with { Region = null } }
            : null;
    }

    /// <summary>
    /// Whether every word that makes up a value read from this place was read
    /// surely. Text that did not come from OCR always is. A value printed more
    /// than once on its page is sure when one printing is. A value a reader
    /// reworded, so that it no longer stands on the page as printed, is sure
    /// only when it shares no text with a word OCR was unsure of.
    /// </summary>
    internal static bool IsSure(IntakeSourceLocator? locator, string value)
    {
        if (!IsOcr(locator) || locator!.Region is not { } region)
        {
            return true;
        }

        var printed = Provenance(region).Lines
            .SelectMany(line => line.Words)
            .SelectMany(word => Tokens(word.Text)
                .Select(token => (Token: token, Sure: IsSure(word))))
            .ToArray();
        if (printed.All(word => word.Sure))
        {
            return true;
        }

        var wanted = Tokens(value);
        if (wanted.Length == 0)
        {
            return true;
        }

        var isPrinted = false;
        for (var start = 0; start <= printed.Length - wanted.Length; start++)
        {
            var place = printed.AsSpan(start, wanted.Length);
            var matches = true;
            var sure = true;
            for (var index = 0; index < wanted.Length && matches; index++)
            {
                matches = string.Equals(place[index].Token, wanted[index], StringComparison.Ordinal);
                sure &= place[index].Sure;
            }

            if (matches && sure)
            {
                return true;
            }

            isPrinted |= matches;
        }

        return !isPrinted
            && !printed.Any(word => !word.Sure
                && wanted.Any(token => SharesText(word.Token, token)));
    }

    /// <summary>
    /// Whether two words are the same, or one holds the other. One or two
    /// characters stand inside too many words to say anything.
    /// </summary>
    private static bool SharesText(string first, string second) =>
        string.Equals(first, second, StringComparison.Ordinal)
        || Math.Min(first.Length, second.Length) >= 3
            && (first.Contains(second, StringComparison.Ordinal)
                || second.Contains(first, StringComparison.Ordinal));

    private static OcrPageProvenance Provenance(string region) =>
        JsonSerializer.Deserialize<OcrPageProvenance>(region, ProvenanceJsonOptions)
            ?? throw new InvalidDataException("The OCR page carries no provenance.");

    private static bool IsOcr(IntakeSourceLocator? locator) =>
        string.Equals(locator?.DocumentRole, DocumentRole, StringComparison.Ordinal);

    /// <summary>The runs of letters and digits in a text, so punctuation and spacing never decide a match.</summary>
    private static string[] Tokens(string text)
    {
        var tokens = new List<string>();
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            if (index < text.Length && char.IsLetterOrDigit(text[index]))
            {
                start = start < 0 ? index : start;
            }
            else if (start >= 0)
            {
                tokens.Add(text[start..index].ToUpperInvariant());
                start = -1;
            }
        }

        return [.. tokens];
    }

    /// <summary>
    /// What the locator's region carries for an OCR page: the provider's lines
    /// and tables, and the hash of the response they came from.
    /// </summary>
    public sealed record OcrPageProvenance(
        IReadOnlyList<IntakeOcrLine> Lines,
        IReadOnlyList<IntakeOcrTable> Tables,
        string ResponseSha256);
}
