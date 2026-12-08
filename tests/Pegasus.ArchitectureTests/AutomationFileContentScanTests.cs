using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Pegasus.Core.Documents;
using Pegasus.Web.Mcp;

namespace Pegasus.ArchitectureTests;

public sealed class AutomationFileContentScanTests
{
    private static readonly byte[] Pdf = "scan-pdf"u8.ToArray();

    [Fact]
    public async Task ScannedPagesAreReturnedAsPicturesInPageOrderAndFitTheEncodedBudget()
    {
        var reader = new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
            new PdfPageText(2, "printed page text", NeedsOcr: false, Truncated: false),
            new PdfPageText(3, string.Empty, NeedsOcr: true, Truncated: false));
        var wide = await DeliverAsync(reader, 100_000);

        Assert.Collection(reader.RenderedPages,
            page => Assert.Equal(1, page),
            page => Assert.Equal(3, page));
        Assert.Collection(wide.Blocks,
            block => Assert.IsType<TextContentBlock>(block),
            block => Assert.IsType<TextContentBlock>(block),
            block => Assert.IsType<ImageContentBlock>(block),
            block => Assert.IsType<TextContentBlock>(block),
            block => Assert.IsType<TextContentBlock>(block),
            block => Assert.IsType<ImageContentBlock>(block));

        var header = Assert.IsType<TextContentBlock>(wide.Blocks[0]).Text;
        var firstPage = Assert.IsType<TextContentBlock>(wide.Blocks[1]).Text;
        var firstImage = Assert.IsType<ImageContentBlock>(wide.Blocks[2]);
        var continuation = "Pages from 2 were not included; call again with fromPage=2. Fetch contentUrl with this bearer token.";
        var exactBudget = Encoding.UTF8.GetByteCount(header)
            + Encoding.UTF8.GetByteCount(firstPage)
            + firstImage.Data.Length
            + Encoding.UTF8.GetByteCount(continuation);

        var bounded = await DeliverAsync(new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
            new PdfPageText(2, "printed page text", NeedsOcr: false, Truncated: false),
            new PdfPageText(3, string.Empty, NeedsOcr: true, Truncated: false)), exactBudget);

        Assert.Equal(exactBudget, EncodedSize(bounded.Blocks));
        Assert.Single(bounded.Blocks.OfType<ImageContentBlock>());
        Assert.Contains("fromPage=2", bounded.Notice, StringComparison.Ordinal);

        var finalPage = await DeliverAsync(new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false)), 100_000);
        var finalImage = Assert.Single(finalPage.Blocks.OfType<ImageContentBlock>());
        var finalPageBudget = EncodedSize(finalPage.Blocks);
        var finalPageAtBudget = await DeliverAsync(new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false)), finalPageBudget);
        Assert.Equal(finalPageBudget, EncodedSize(finalPageAtBudget.Blocks));
        Assert.Single(finalPageAtBudget.Blocks.OfType<ImageContentBlock>());
        Assert.Equal(
            finalImage.Data.ToArray(),
            Assert.Single(finalPageAtBudget.Blocks.OfType<ImageContentBlock>()).Data.ToArray());
    }

    [Fact]
    public async Task FromPageReturnsTheLastPageAndRefusesInvalidPageSelections()
    {
        var lastPage = new PageReader(
            new PdfPageText(1, "one", NeedsOcr: false, Truncated: false),
            new PdfPageText(2, "two", NeedsOcr: false, Truncated: false),
            new PdfPageText(3, string.Empty, NeedsOcr: true, Truncated: false));

        var last = await DeliverAsync(lastPage, 100_000, fromPage: 3);

        Assert.Collection(lastPage.RenderedPages, page => Assert.Equal(3, page));
        Assert.Contains(last.Blocks.OfType<TextContentBlock>(), block => block.Text.StartsWith("Page 3 of 3", StringComparison.Ordinal));

        var beyond = await Assert.ThrowsAsync<McpException>(
            () => DeliverAsync(new PageReader(
                new PdfPageText(1, "one", NeedsOcr: false, Truncated: false)), 100_000, fromPage: 2));
        Assert.Contains("1 page", beyond.Message, StringComparison.Ordinal);

        var belowOne = await Assert.ThrowsAsync<McpException>(
            () => DeliverAsync(new PageReader(), 100_000, fromPage: 0));
        Assert.Contains("1 or greater", belowOne.Message, StringComparison.Ordinal);

        var nonPdf = await Assert.ThrowsAsync<McpException>(
            () => AutomationFileContent.DeliverAsync(
                new PageImageRenderer(),
                new PageReader(),
                "note.txt",
                "text/plain",
                1,
                "sha",
                "x"u8.ToArray(),
                100_000,
                "/automation/file",
                CancellationToken.None,
                fromPage: 1,
                renderScannedPages: true));
        Assert.Contains("only valid for a PDF", nonPdf.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUndrawableOrThrowingPageKeepsItsTextLine()
    {
        var reader = new PageReader(
            new PdfPageText(1, "fallback words", NeedsOcr: true, Truncated: false),
            new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false))
            .CannotDraw(1)
            .ThrowOnDraw(2);

        var result = await AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            reader,
            "media.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            100_000,
            "none: WhatsApp files are handed over inline only",
            CancellationToken.None,
            renderScannedPages: true,
            contentUrlAvailable: false);

        Assert.Contains(result.Blocks.OfType<TextContentBlock>(), block =>
            block.Text.Contains("Page 1 of 2", StringComparison.Ordinal)
                && block.Text.Contains("fallback words", StringComparison.Ordinal));
        Assert.Empty(result.Blocks.OfType<ImageContentBlock>());
        Assert.Null(result.Notice);
    }

    [Fact]
    public async Task WhatsAppContinuationNamesTheNextPageWithoutAContentUrl()
    {
        var reader = new PageReader(new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false));
        var header = (await AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            reader,
            "media.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            100_000,
            "none: WhatsApp files are handed over inline only",
            CancellationToken.None,
            renderScannedPages: true,
            contentUrlAvailable: false)).Blocks.OfType<TextContentBlock>().First().Text;
        const string continuation = "Pages from 1 were not included; call again with fromPage=1.";
        var exactBudget = Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetByteCount(continuation);

        var result = await AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            new PageReader(new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false)),
            "media.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            exactBudget,
            "none: WhatsApp files are handed over inline only",
            CancellationToken.None,
            renderScannedPages: true,
            contentUrlAvailable: false);

        Assert.Equal(exactBudget, EncodedSize(result.Blocks));
        Assert.True(result.ContentIncluded);
        Assert.Contains("fromPage=1", result.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("contentUrl", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneByteBelowTheHeaderAndContinuationBoundaryIsWithheldForBothSingleDownloadForms()
    {
        var documentReader = new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
            new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false));
        var documentFull = await DeliverAsync(documentReader, 100_000);
        var documentHeader = Assert.IsType<TextContentBlock>(documentFull.Blocks[0]).Text;
        const string documentContinuation = "Pages from 1 were not included; call again with fromPage=1. Fetch contentUrl with this bearer token.";
        var documentBoundary = Encoding.UTF8.GetByteCount(documentHeader)
            + Encoding.UTF8.GetByteCount(documentContinuation);
        var documentLimit = documentBoundary - 1;

        // The header is H bytes and both page notices are 100 ASCII bytes. At H+99,
        // page 1 reserves the 100-byte page-2 notice, leaving -1 bytes for its
        // 57-byte heading and 8-byte base64 image; the final page-1 notice also
        // makes the header-plus-notice response one byte too large.
        var document = await DeliverAsync(
            new PageReader(
                new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
                new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false)),
            documentLimit);

        Assert.False(document.ContentIncluded);
        Assert.Equal(
            AutomationFileContent.InlineLimitNotice(Pdf.Length, "application/pdf", documentLimit),
            document.Notice);
        Assert.Single(document.Blocks.OfType<TextContentBlock>());
        Assert.Empty(document.Blocks.OfType<ImageContentBlock>());
        Assert.Contains("contentUrl:", Assert.IsType<TextContentBlock>(document.Blocks[0]).Text, StringComparison.Ordinal);

        var whatsappReader = new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false));
        var whatsappFull = await AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            whatsappReader,
            "media.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            100_000,
            "none: WhatsApp files are handed over inline only",
            CancellationToken.None,
            renderScannedPages: true,
            contentUrlAvailable: false);
        var whatsappHeader = Assert.IsType<TextContentBlock>(whatsappFull.Blocks[0]).Text;
        const string whatsappContinuation = "Pages from 1 were not included; call again with fromPage=1.";
        var whatsappBoundary = Encoding.UTF8.GetByteCount(whatsappHeader)
            + Encoding.UTF8.GetByteCount(whatsappContinuation);
        var whatsappLimit = whatsappBoundary - 1;
        // The header is H bytes; the notice is 59 bytes. At H+58, the 57-byte
        // page heading leaves 1 byte for the image, whose already-base64 Data is
        // 8 bytes (6 raw bytes). It cannot fit, and H+59 for the notice is one
        // byte over the limit, so the result must use the no-URL withheld form.
        var whatsapp = await AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            new PageReader(new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false)),
            "media.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            whatsappLimit,
            "none: WhatsApp files are handed over inline only",
            CancellationToken.None,
            renderScannedPages: true,
            contentUrlAvailable: false);

        Assert.False(whatsapp.ContentIncluded);
        Assert.Equal(
            AutomationFileContent.InlineLimitNotice(
                Pdf.Length,
                "application/pdf",
                whatsappLimit,
                contentUrlAvailable: false),
            whatsapp.Notice);
        Assert.Single(whatsapp.Blocks.OfType<TextContentBlock>());
        Assert.Empty(whatsapp.Blocks.OfType<ImageContentBlock>());
        Assert.DoesNotContain("contentUrl", Assert.IsType<TextContentBlock>(whatsapp.Blocks[0]).Text, StringComparison.Ordinal);
    }

    private static Task<AutomationFileDelivery> DeliverAsync(
        PageReader reader,
        int inlineLimit,
        int? fromPage = null) =>
        AutomationFileContent.DeliverAsync(
            new PageImageRenderer(),
            reader,
            "scan.pdf",
            "application/pdf",
            Pdf.Length,
            "sha",
            Pdf,
            inlineLimit,
            "/automation/file",
            CancellationToken.None,
            fromPage,
            renderScannedPages: true);

    private static int EncodedSize(IEnumerable<ContentBlock> blocks) => blocks.Sum(block => block switch
    {
        TextContentBlock text => Encoding.UTF8.GetByteCount(text.Text),
        ImageContentBlock image => image.Data.Length,
        _ => 0
    });

    private sealed class PageReader(params PdfPageText[] pages) : IExtractPdfPageText
    {
        private readonly HashSet<int> blank = [];
        private readonly HashSet<int> throwing = [];

        public List<int> RenderedPages { get; } = [];

        public PageReader CannotDraw(int pageNumber)
        {
            blank.Add(pageNumber);
            return this;
        }

        public PageReader ThrowOnDraw(int pageNumber)
        {
            throwing.Add(pageNumber);
            return this;
        }

        public Task<PdfTextExtraction?> ExtractAsync(
            ReadOnlyMemory<byte> content,
            int maximumCharacters,
            CancellationToken cancellationToken,
            Func<string, bool>? stopAfterPage = null,
            int fromPage = 1)
        {
            var selected = pages.Where(page => page.Number >= fromPage).ToArray();
            return Task.FromResult<PdfTextExtraction?>(new PdfTextExtraction(pages.Length, selected));
        }

        public Task<ReadOnlyMemory<byte>?> RenderPageAsync(
            ReadOnlyMemory<byte> content,
            int pageNumber,
            int longestEdge,
            CancellationToken cancellationToken)
        {
            RenderedPages.Add(pageNumber);
            if (throwing.Contains(pageNumber))
            {
                throw new InvalidOperationException("PDFium draw failed");
            }

            // The cast matters: a bare null would convert to an empty ReadOnlyMemory, not to no page.
            return Task.FromResult(
                blank.Contains(pageNumber) ? (ReadOnlyMemory<byte>?)null : new ReadOnlyMemory<byte>([1, 2, 3, 4, 5, 6]));
        }
    }

    private sealed class PageImageRenderer : IRenderImageForDelivery
    {
        public int MinimumBytes => 1;

        public Task<DeliveryImageRendering> RenderAsync(
            ReadOnlyMemory<byte> content,
            int longestEdge,
            int maximumBytes,
            CancellationToken cancellationToken) =>
            Task.FromResult(maximumBytes < content.Length
                ? DeliveryImageRendering.Refused(DeliveryImageRefusal.NoQualityFits)
                : DeliveryImageRendering.Rendered(new(
                    content.ToArray(),
                    "image/jpeg",
                    longestEdge,
                    longestEdge,
                    Downscaled: false)));
    }
}
