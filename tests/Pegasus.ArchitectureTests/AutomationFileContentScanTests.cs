using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Pegasus.Core.Documents;
using Pegasus.Web.Mcp;

namespace Pegasus.ArchitectureTests;

public sealed class AutomationFileContentScanTests
{
    private const string NoOtherWay = "Pegasus has no other way to hand a WhatsApp file over.";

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
    public async Task LaterDownscaledPageIsDeferredAndFirstDownscaledPageIsDelivered()
    {
        var laterReader = new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
            new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false));
        var laterRenderer = new PageImageRenderer().DownscalePage(2);

        var later = await DeliverAsync(laterReader, 100_000, renderer: laterRenderer);

        Assert.Collection(laterReader.RenderedPages,
            page => Assert.Equal(1, page),
            page => Assert.Equal(2, page));
        Assert.Single(later.Blocks.OfType<ImageContentBlock>());
        Assert.Contains(later.Blocks.OfType<TextContentBlock>(), block =>
            block.Text.StartsWith("Page 1 of 2", StringComparison.Ordinal));
        Assert.Contains("Pages from 2 were not included; call again with fromPage=2", later.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain(later.Blocks.OfType<TextContentBlock>(), block =>
            block.Text.StartsWith("Page 2 of 2", StringComparison.Ordinal));

        var firstReader = new PageReader(new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false));
        var firstRenderer = new PageImageRenderer().DownscalePage(1);

        var first = await DeliverAsync(firstReader, 100_000, renderer: firstRenderer);

        Assert.Collection(firstReader.RenderedPages, page => Assert.Equal(1, page));
        Assert.Single(first.Blocks.OfType<ImageContentBlock>());
        Assert.True(first.ContentIncluded);
        Assert.Null(first.Notice);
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
            "/automation/file",
            CancellationToken.None,
            renderScannedPages: true);

        Assert.Contains(result.Blocks.OfType<TextContentBlock>(), block =>
            block.Text.Contains("Page 1 of 2", StringComparison.Ordinal)
                && block.Text.Contains("fallback words", StringComparison.Ordinal));
        Assert.Empty(result.Blocks.OfType<ImageContentBlock>());
        Assert.Null(result.Notice);
    }

    [Fact]
    public async Task OneByteBelowTheHeaderAndContinuationBoundaryIsWithheldForDocumentDownload()
    {
        var documentReader = new PageReader(
            new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
            new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false));
        var documentFull = await DeliverAsync(documentReader, 100_000);
        var documentHeader = Assert.IsType<TextContentBlock>(documentFull.Blocks[0]).Text;
        const string documentContinuation = "Pages from 1 were not included; call again with fromPage=1. Fetch contentUrl with this bearer token.";
        var documentBoundary = Encoding.UTF8.GetByteCount(documentHeader)
            + Encoding.UTF8.GetByteCount(documentContinuation);

        var exactOverhead = await DeliverAsync(
            new PageReader(
                new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
                new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false)),
            documentBoundary);

        Assert.False(exactOverhead.ContentIncluded);
        Assert.Equal(
            AutomationFileContent.InlineLimitNotice(Pdf.Length, "application/pdf", documentBoundary),
            exactOverhead.Notice);
        Assert.Single(exactOverhead.Blocks.OfType<TextContentBlock>());
        Assert.Empty(exactOverhead.Blocks.OfType<ImageContentBlock>());

        const int pageHeadingBytes = 57;
        const int minimumImageDataBytes = 8;
        var firstPageBudget = documentBoundary + pageHeadingBytes + minimumImageDataBytes;

        // H+100 is the header plus the 100-byte continuation. Page 1 adds its
        // 57-byte heading and the fake renderer's 6 raw bytes (8 base64 bytes):
        // H+65. Three pages, so page 2 is not the last and must reserve the
        // 100-byte line naming page 3: H+65+65+100 = H+230, over H+165, and it
        // is left out. The answer is H+65 plus the 100-byte line naming page 2,
        // H+165 exactly. (With two pages, page 2 would be the last, reserve no
        // line, and fit at H+130.) "3 page(s)" and "Page 1 of 3" are as long as
        // their two-page forms, so H and the heading are unchanged.
        var firstPageFits = await DeliverAsync(
            new PageReader(
                new PdfPageText(1, string.Empty, NeedsOcr: true, Truncated: false),
                new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false),
                new PdfPageText(3, string.Empty, NeedsOcr: true, Truncated: false)),
            firstPageBudget);

        Assert.True(firstPageFits.ContentIncluded);
        Assert.Equal(firstPageBudget, EncodedSize(firstPageFits.Blocks));
        Assert.Single(firstPageFits.Blocks.OfType<ImageContentBlock>());
        Assert.Contains(firstPageFits.Blocks.OfType<TextContentBlock>(), block =>
            block.Text.StartsWith("Page 1 of 3", StringComparison.Ordinal));
        Assert.Contains("fromPage=2", firstPageFits.Notice, StringComparison.Ordinal);

        var documentLimit = documentBoundary - 1;

        // The header is H bytes and both page notices are 100 ASCII bytes. At H+99,
        // page 1's 57-byte heading plus 8-byte image and its reserved 100-byte
        // page-2 notice need H+165, so no page content fits. The fallback header
        // plus page-1 notice is H+100, one byte above the limit.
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
    }

    [Fact]
    public async Task TextPdfChargesCompleteUtf8PagesAtExactFitAndOneByteShort()
    {
        var text = string.Concat(Enumerable.Repeat("£ café 🚗 ", 60));
        var full = await DeliverAsync(new PageReader(new PdfPageText(1, text, NeedsOcr: false, Truncated: false)), 100_000);
        Assert.True(full.ContentIncluded);
        Assert.Null(full.Notice);
        var exact = EncodedSize(full.Blocks);
        var fits = await DeliverAsync(new PageReader(new PdfPageText(1, text, NeedsOcr: false, Truncated: false)), exact);
        Assert.True(fits.ContentIncluded);
        Assert.Equal(exact, EncodedSize(fits.Blocks));
        Assert.Contains(fits.Blocks.OfType<TextContentBlock>(), block => block.Text.Contains(text, StringComparison.Ordinal));

        var shortByOne = await DeliverAsync(new PageReader(new PdfPageText(1, text, NeedsOcr: false, Truncated: false)), exact - 1);
        Assert.False(shortByOne.ContentIncluded);
        Assert.Contains("contentUrl:", Assert.IsType<TextContentBlock>(Assert.Single(shortByOne.Blocks)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AllTextPagesFitExactlyWithoutReservingAnUnusedNotice()
    {
        var first = new PdfPageText(1, new string('A', 80), NeedsOcr: false, Truncated: false);
        var last = new PdfPageText(2, new string('B', 80), NeedsOcr: false, Truncated: false);
        var unrestricted = await DeliverAsync(new PageReader(first, last), 100_000);
        var exact = EncodedSize(unrestricted.Blocks);

        var result = await DeliverAsync(new PageReader(first, last), exact);

        Assert.True(result.ContentIncluded);
        Assert.Null(result.Notice);
        Assert.Equal(exact, EncodedSize(result.Blocks));
        Assert.Collection(result.Blocks.OfType<TextContentBlock>(),
            block => Assert.Contains("2 page(s)", block.Text, StringComparison.Ordinal),
            block => Assert.Contains(first.Text, block.Text, StringComparison.Ordinal),
            block => Assert.Contains(last.Text, block.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TruncatedOnlyOrLastPageIsNeverPresentedAsComplete()
    {
        var only = await DeliverAsync(new PageReader(new PdfPageText(1, "partial", NeedsOcr: false, Truncated: true)), 100_000);
        Assert.False(only.ContentIncluded);
        Assert.DoesNotContain(only.Blocks.OfType<TextContentBlock>(), block => block.Text.Contains("partial", StringComparison.Ordinal));

        var second = await DeliverAsync(new PageReader(
            new PdfPageText(1, "first complete", NeedsOcr: false, Truncated: false),
            new PdfPageText(2, "second partial", NeedsOcr: false, Truncated: true)), 100_000);
        Assert.True(second.ContentIncluded);
        Assert.Contains("fromPage=2", second.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain(second.Blocks.OfType<TextContentBlock>(), block => block.Text.Contains("second partial", StringComparison.Ordinal));
        var resumed = await DeliverAsync(new PageReader(
            new PdfPageText(1, "first complete", NeedsOcr: false, Truncated: false),
            new PdfPageText(2, "second complete", NeedsOcr: false, Truncated: false)), 100_000, fromPage: 2);
        Assert.Contains(resumed.Blocks.OfType<TextContentBlock>(), block => block.Text.Contains("second complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TextPageReservesTheOmittedScannedPagesNotice()
    {
        var first = new PdfPageText(1, new string('A', 400), NeedsOcr: false, Truncated: false);
        var scan = new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false);
        var third = new PdfPageText(3, "third", NeedsOcr: false, Truncated: false);
        var all = await DeliverAsync(new PageReader(first, scan, third), 100_000);
        var header = Assert.IsType<TextContentBlock>(all.Blocks[0]).Text;
        var page = Assert.IsType<TextContentBlock>(all.Blocks[1]).Text;
        const string continuation = "Pages from 2 were not included; call again with fromPage=2. Fetch contentUrl with this bearer token.";
        var limit = Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetByteCount(page) + Encoding.UTF8.GetByteCount(continuation);
        var bounded = await DeliverAsync(new PageReader(first, scan, third), limit);
        Assert.True(bounded.ContentIncluded);
        Assert.Equal(limit, EncodedSize(bounded.Blocks));
        Assert.Contains("fromPage=2", bounded.Notice, StringComparison.Ordinal);
        Assert.Empty(bounded.Blocks.OfType<ImageContentBlock>());
    }

    [Fact]
    public async Task ACutShortPdfOffersContentUrlOnlyWhenTheFileHasOne()
    {
        PdfPageText[] pages =
        [
            new(1, "one", NeedsOcr: false, Truncated: false),
            new(2, "two", NeedsOcr: false, Truncated: false),
            new(3, "three", NeedsOcr: false, Truncated: false)
        ];

        var withUrl = await PageTextAsync(new PageReader(pages).Returning(1), "/automation/file", null);
        var withoutUrl = await PageTextAsync(new PageReader(pages).Returning(1), null, NoOtherWay);

        Assert.Equal(
            "Only 1 of 3 pages fit the inline limit of 100 characters; raise maxInlineBytes or fetch contentUrl.",
            withUrl.Notice);
        Assert.EndsWith(
            " 3 page(s); text follows per page. The PDF itself is at contentUrl.",
            Assert.IsType<TextContentBlock>(withUrl.Blocks[0]).Text,
            StringComparison.Ordinal);
        Assert.Equal(
            "Only 1 of 3 pages fit the inline limit of 100 characters; raise maxInlineBytes.",
            withoutUrl.Notice);
        Assert.EndsWith(
            " 3 page(s); text follows per page.",
            Assert.IsType<TextContentBlock>(withoutUrl.Blocks[0]).Text,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            withoutUrl.Blocks.OfType<TextContentBlock>(),
            block => block.Text.Contains("contentUrl", StringComparison.Ordinal));

        static Task<AutomationFileDelivery> PageTextAsync(PageReader reader, string? contentUrl, string? noContentUrlStep) =>
            AutomationFileContent.DeliverAsync(
                new PageImageRenderer(),
                reader,
                "scan.pdf",
                "application/pdf",
                Pdf.Length,
                "sha",
                Pdf,
                100,
                contentUrl,
                CancellationToken.None,
                noContentUrlStep: noContentUrlStep);
    }

    [Fact]
    public async Task WithNoContentUrlTheContinuationDropsTheFetchAndIsChargedExactly()
    {
        var first = new PdfPageText(1, new string('A', 400), NeedsOcr: false, Truncated: false);
        var scan = new PdfPageText(2, string.Empty, NeedsOcr: true, Truncated: false);
        var third = new PdfPageText(3, "third", NeedsOcr: false, Truncated: false);
        var all = await WithoutUrlAsync(new PageReader(first, scan, third), 100_000);
        var header = Assert.IsType<TextContentBlock>(all.Blocks[0]).Text;
        var page = Assert.IsType<TextContentBlock>(all.Blocks[1]).Text;
        const string continuation = "Pages from 2 were not included; call again with fromPage=2.";
        var limit = Encoding.UTF8.GetByteCount(header) + Encoding.UTF8.GetByteCount(page) + Encoding.UTF8.GetByteCount(continuation);

        var bounded = await WithoutUrlAsync(new PageReader(first, scan, third), limit);

        Assert.True(bounded.ContentIncluded);
        Assert.Equal(continuation, bounded.Notice);
        Assert.Equal(limit, EncodedSize(bounded.Blocks));
        Assert.EndsWith(" 3 page(s); page text and scanned page pictures follow.", header, StringComparison.Ordinal);

        var withheld = await WithoutUrlAsync(new PageReader(first, scan, third), limit - 1);

        Assert.False(withheld.ContentIncluded);
        Assert.Equal(
            AutomationFileContent.InlineLimitNotice(Pdf.Length, "application/pdf", limit - 1, NoOtherWay),
            withheld.Notice);
        Assert.EndsWith(
            "). " + withheld.Notice,
            Assert.IsType<TextContentBlock>(Assert.Single(withheld.Blocks)).Text,
            StringComparison.Ordinal);

        static Task<AutomationFileDelivery> WithoutUrlAsync(PageReader reader, int inlineLimit) =>
            AutomationFileContent.DeliverAsync(
                new PageImageRenderer(),
                reader,
                "scan.pdf",
                "application/pdf",
                Pdf.Length,
                "sha",
                Pdf,
                inlineLimit,
                null,
                CancellationToken.None,
                renderScannedPages: true,
                noContentUrlStep: NoOtherWay);
    }

    private static Task<AutomationFileDelivery> DeliverAsync(
        PageReader reader,
        int inlineLimit,
        int? fromPage = null,
        PageImageRenderer? renderer = null) =>
        AutomationFileContent.DeliverAsync(
            renderer ?? new PageImageRenderer(),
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
        private int? returned;

        public List<int> RenderedPages { get; } = [];

        /// <summary>Only the first <paramref name="count"/> pages are extracted, as when the character limit stops the extractor.</summary>
        public PageReader Returning(int count)
        {
            returned = count;
            return this;
        }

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
            var selected = pages.Where(page => page.Number >= fromPage).Take(returned ?? int.MaxValue).ToArray();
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
                blank.Contains(pageNumber)
                    ? (ReadOnlyMemory<byte>?)null
                    : new ReadOnlyMemory<byte>([(byte)pageNumber, 2, 3, 4, 5, 6]));
        }
    }

    private sealed class PageImageRenderer : IRenderImageForDelivery
    {
        private readonly HashSet<int> downscaledPages = [];

        public int MinimumBytes => 1;

        public PageImageRenderer DownscalePage(int pageNumber)
        {
            downscaledPages.Add(pageNumber);
            return this;
        }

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
                    Downscaled: downscaledPages.Contains(content.Span[0]))));
    }
}
