using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// OCR text enters a reading in the reader's own shape: labelled by document
/// and page, with the OCR provenance in the locator. That is what lets the
/// instruction reader and the third-party report reader read an OCR page
/// exactly as they read an embedded-text page.
/// </summary>
public sealed class IntakeOcrTextTests
{
    private const string SourceHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ResponseHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    [Fact]
    public void OcrPagesBecomeReaderShapedFragmentsWithOcrProvenance()
    {
        var read = IntakeOcrText.ReadResult(
            "uploaded mail.eml, attachment 2: report.pdf",
            SourceHash,
            Result(new IntakeOcrPage(3, "Page three", [], []), new IntakeOcrPage(1, "Page one", [], [])));

        Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
        Assert.Equal("azure-document-intelligence/prebuilt-layout", read.ReaderKey);
        Assert.Equal("2024-11-30", read.ReaderVersion);
        Assert.False(read.RequiresOcr);
        Assert.Empty(read.ScannedPdfPages);
        Assert.Collection(
            read.Content,
            first =>
            {
                Assert.Equal("uploaded mail.eml, attachment 2: report.pdf, page 1", first.SourceLabel);
                Assert.Equal("Page one", first.Text);
                Assert.Equal(IntakeEvidenceSource.PdfContent, first.Source);
                Assert.Equal(1, first.Locator!.Page);
                Assert.Equal(IntakeOcrText.DocumentRole, first.Locator.DocumentRole);
                Assert.Equal(SourceHash, first.Locator.Sha256);
                Assert.Contains(ResponseHash, first.Locator.Region, StringComparison.Ordinal);
            },
            second =>
            {
                Assert.Equal("uploaded mail.eml, attachment 2: report.pdf, page 3", second.SourceLabel);
                Assert.Equal(3, second.Locator!.Page);
            });
    }

    [Fact]
    public void ABlankOcrPageProducesNoFragment()
    {
        var read = IntakeOcrText.ReadResult(
            "uploaded scan.pdf",
            SourceHash,
            Result(new IntakeOcrPage(1, "   ", [], []), new IntakeOcrPage(2, "Second page", [], [])));

        var fragment = Assert.Single(read.Content);
        Assert.Equal("uploaded scan.pdf, page 2", fragment.SourceLabel);
    }

    [Fact]
    public void MergeReplacesOnlyTheQualifiedPagesOfTheOcrDocument()
    {
        var ordinary = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                new(IntakeEvidenceSource.EmailBody, "uploaded mail.eml, message body", "Please see the attached report."),
                new(IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 1: letter.pdf, page 1", "The letter", IntakeSourceLocator.ForPage(1)),
                new(IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 2: report.pdf, page 1", "Readable cover", IntakeSourceLocator.ForPage(1)),
                new(IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 2: report.pdf, page 2", "x", IntakeSourceLocator.ForPage(2))
            ],
            [],
            [],
            true,
            OcrCandidates:
            [
                new("uploaded mail.eml, attachment 2: report.pdf", 2),
                new("uploaded mail.eml, attachment 2: report.pdf", 3),
                new("uploaded mail.eml, attachment 3: invoice.pdf", 1)
            ],
            ReaderKey: "mimekit_pdfpig_openxml",
            ReaderVersion: "r");

        var merged = IntakeOcrText.Merge(
            ordinary,
            "uploaded mail.eml, attachment 2: report.pdf",
            SourceHash,
            [2, 3],
            Result(new IntakeOcrPage(2, "OCR page two", [], []), new IntakeOcrPage(3, "OCR page three", [], [])));

        // Everything that is not the OCR'd document's qualified pages survives.
        Assert.Contains(merged.Content, fragment => fragment.Text == "Please see the attached report.");
        Assert.Contains(merged.Content, fragment => fragment.Text == "The letter");
        Assert.Contains(merged.Content, fragment => fragment.Text == "Readable cover");
        // The stale embedded text of a qualified page goes; its OCR text comes.
        Assert.DoesNotContain(merged.Content, fragment => fragment.Text == "x");
        Assert.Contains(merged.Content, fragment =>
            fragment.Text == "OCR page two"
            && fragment.SourceLabel == "uploaded mail.eml, attachment 2: report.pdf, page 2");
        Assert.Contains(merged.Content, fragment => fragment.Text == "OCR page three");
        // The other document's scanned page still awaits its own OCR.
        var remaining = Assert.Single(merged.ScannedPdfPages);
        Assert.Equal("uploaded mail.eml, attachment 3: invoice.pdf", remaining.SourceLabel);
        Assert.True(merged.RequiresOcr);
        // The whole-source provenance stays the reader's.
        Assert.Equal("mimekit_pdfpig_openxml", merged.ReaderKey);
    }

    [Fact]
    public void MergeOfTheOnlyScannedDocumentLeavesNothingAwaitingOcr()
    {
        var ordinary = new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [],
            [],
            [
                new(IntakeOcrText.ScannedPageIssueCode, "Page 1 is a scan.", IntakeEvidenceSource.PdfContent),
                new("another-issue", "Kept.", IntakeEvidenceSource.PdfContent)
            ],
            true,
            OcrCandidates: [new("uploaded scan.pdf", 1)],
            Pdfs: [new("uploaded scan.pdf", IsRoot: true, PageCount: 1, HasTextLayer: false)]);

        var merged = IntakeOcrText.Merge(ordinary, "uploaded scan.pdf", SourceHash, [1], Result(new IntakeOcrPage(1, "Text", [], [])));

        Assert.False(merged.RequiresOcr);
        Assert.Empty(merged.ScannedPdfPages);
        Assert.Single(merged.Content);
        // It is a readable document now, and no page is reported as a scan.
        Assert.True(Assert.Single(merged.PdfReadings).HasTextLayer);
        Assert.Equal("another-issue", Assert.Single(merged.Issues).Code);
    }

    /// <summary>
    /// A cell's column is its place among its row's cells, as in a Word table:
    /// one running across two columns takes one place, one running down from
    /// the row above keeps its place, and a blank one yields nothing.
    /// </summary>
    [Fact]
    public void TableCellsFollowTheirPageAndArePlacedAsTheWordReaderPlacesThem()
    {
        var page = Assert.Single(OcrScan.Page(
            "Heading Other\nBeside",
            [
                new(1, 1, "Heading", null, ColumnSpan: 2),
                new(1, 3, "Other", null),
                new(2, 2, "Beside", null),
                new(2, 3, " ", null)
            ]));

        var content = IntakeOcrText.WithTableCells([page]);

        Assert.Same(page, content[0]);
        Assert.Equal(
            [("T1R1C1", "Heading"), ("T1R1C2", "Other"), ("T1R2C2", "Beside")],
            content.Skip(1).Select(cell => (cell.Locator!.Cell, cell.Text)));
        Assert.Equal("uploaded scan.pdf, page 1, table 1 row 1 column 2", content[2].SourceLabel);
        Assert.All(content, fragment => Assert.Equal(1, fragment.Locator!.Page));
    }

    [Fact]
    public void EmbeddedTextGainsNoTableCells()
    {
        IntakeContentFragment[] typed =
            [new(IntakeEvidenceSource.PdfContent, "uploaded letter.pdf, page 1", "Text", IntakeSourceLocator.ForPage(1))];

        Assert.Equal(typed, IntakeOcrText.WithTableCells(typed));
    }

    [Fact]
    public void AResultWithoutItsResponseHashIsRefused()
    {
        var result = new IntakeOcrResult(
            IntakeOcrState.Completed,
            "azure-document-intelligence",
            "prebuilt-layout",
            "2024-11-30",
            Pages: [new(1, "Text", [], [])]);

        Assert.Throws<ArgumentException>(() => IntakeOcrText.ReadResult("uploaded scan.pdf", SourceHash, result));
    }

    private static IntakeOcrResult Result(params IntakeOcrPage[] pages) =>
        new(
            IntakeOcrState.Completed,
            "azure-document-intelligence",
            "prebuilt-layout",
            "2024-11-30",
            ProviderOperationId: "op-1",
            ResponseSha256: ResponseHash,
            Pages: pages);
}
