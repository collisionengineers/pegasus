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
    /// its place among the row's cells.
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
    /// The fields as a receipt records them. A value read from an OCR page names
    /// its page and place, and leaves the page's whole output behind: the OCR
    /// operation keeps that.
    /// </summary>
    internal static IReadOnlyList<InstructionReviewField> WithoutPageOutput(
        IReadOnlyList<InstructionReviewField> fields) =>
        [.. fields.Select(field => field.Candidates.Any(candidate => IsOcr(candidate.Locator))
            ? field with
            {
                Candidates = [.. field.Candidates.Select(candidate => IsOcr(candidate.Locator)
                    ? candidate with { Locator = candidate.Locator! with { Region = null } }
                    : candidate)]
            }
            : field)];

    private static OcrPageProvenance Provenance(string region) =>
        JsonSerializer.Deserialize<OcrPageProvenance>(region, ProvenanceJsonOptions)
            ?? throw new InvalidDataException("The OCR page carries no provenance.");

    private static bool IsOcr(IntakeSourceLocator? locator) =>
        string.Equals(locator?.DocumentRole, DocumentRole, StringComparison.Ordinal);

    /// <summary>
    /// What the locator's region carries for an OCR page: the provider's lines
    /// and tables, and the hash of the response they came from.
    /// </summary>
    public sealed record OcrPageProvenance(
        IReadOnlyList<IntakeOcrLine> Lines,
        IReadOnlyList<IntakeOcrTable> Tables,
        string ResponseSha256);
}
