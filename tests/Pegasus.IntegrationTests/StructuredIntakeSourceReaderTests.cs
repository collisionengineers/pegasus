using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Infrastructure.Intake;
using Pegasus.IntegrationTests.DocumentExtraction;
using SkiaSharp;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The real MimeKit/PdfPig/Open XML reader against synthesized fixtures, on the
/// structure it is now required to report.
///
/// The fixtures are structural and non-domain: an e-mail forwarded once, and a
/// Word document laid out as a labelled table. No genuine correspondence is
/// embedded here — the genuine local corpus is exercised by
/// <c>MultiFormatGenuineCorpusWebTests</c>, which reads the originals in place.
/// </summary>
public sealed class StructuredIntakeSourceReaderTests
{
    private static readonly DateTimeOffset Received = new(2026, 5, 4, 8, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void FullPageRasterCoverageUsesRotatedVisibleCoordinates(int rotation)
    {
        // Geometry only: no fabricated instruction or raster document. PdfPig
        // offsets the crop origin and rotates content into this display space.
        var visible = new CropBox(new PdfRectangle(20, 30, 220, 130))
            .GetVisibleBounds(new PageRotationDegrees(rotation));
        var image = rotation switch
        {
            90 => new PdfRectangle(visible.TopRight, visible.BottomRight, visible.TopLeft, visible.BottomLeft),
            180 => new PdfRectangle(visible.BottomRight, visible.BottomLeft, visible.TopRight, visible.TopLeft),
            270 => new PdfRectangle(visible.BottomLeft, visible.TopLeft, visible.BottomRight, visible.TopRight),
            _ => visible
        };
        Assert.Equal(1, MimeKitPdfPigOpenXmlIntakeSourceReader.Coverage(image, visible), 10);
    }

    [Theory]
    [InlineData(80, 0.2)]
    [InlineData(100, 0)]
    [InlineData(120, 0)]
    public void RasterCoverageClipsImagesOutsideTheVisibleCrop(double left, double expected)
    {
        var visible = new CropBox(new PdfRectangle(20, 30, 220, 130))
            .GetVisibleBounds(new PageRotationDegrees(270));
        var image = new PdfRectangle(left, 0, left + 100, 200);
        Assert.Equal(expected, MimeKitPdfPigOpenXmlIntakeSourceReader.Coverage(image, visible), 10);
    }

    /// <summary>
    /// Operator, 12 October 2026: an image budget stops images only. Page one
    /// places an image whose declared samples exceed the bound on one
    /// picture; every page's text is still read, no later image is extracted, and
    /// the image stop is recorded with one limit issue while the text read completes.
    /// </summary>
    [Fact]
    public async Task APdfPixelBudgetTripKeepsTheTextOfEveryPage()
    {
        var result = await ReadAsync(new TestEmail(
            "report.pdf",
            "application/pdf",
            BuildTwoPagePdfOverThePixelBudget("First page of the report", "Second page of the report")));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.False(result.IsIncomplete);
        Assert.True(result.ImageBudgetStopped);
        var limit = Assert.Single(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Equal("uploaded report.pdf expands beyond the safe decoded-image pixel limit.", limit.Reason);
        Assert.Contains(result.Content, fragment =>
            fragment.SourceLabel == "uploaded report.pdf, page 1"
            && fragment.Text.Contains("First page of the report", StringComparison.Ordinal));
        Assert.Contains(result.Content, fragment =>
            fragment.SourceLabel == "uploaded report.pdf, page 2"
            && fragment.Text.Contains("Second page of the report", StringComparison.Ordinal));
        Assert.Empty(result.AssetCandidates);
    }

    /// <summary>
    /// #1493 (criterion 10): a letterhead placed on every page of a ten
    /// page report is one image object to the reader. Every placement is its
    /// own candidate, all ten share one converted buffer, and the reading
    /// states the report's ten pages and its readable text layer.
    /// </summary>
    [Fact]
    public async Task ALetterheadOnEveryPageIsConvertedOnceAndTheReportIsStated()
    {
        var letterhead = new PdfFixtureImage(
            PhotoWidth,
            PhotoHeight,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
            Jpeg(PhotographPixels(31)),
            "100 0 0 100 20 680");
        var result = await ReadAsync(new TestEmail(
            "letterheaded-report.pdf",
            "application/pdf",
            BuildPdf([.. Enumerable.Range(1, 10).Select(page => new PdfFixturePage(ReadableReportPage(page), letterhead))])));

        var placements = result.AssetCandidates.Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage).ToArray();
        Assert.Equal(Enumerable.Range(1, 10), placements.Select(asset => asset.PageNumber!.Value));
        var buffers = placements
            .Select(asset => MemoryMarshal.TryGetArray(asset.Content, out var segment) ? segment.Array : null)
            .Distinct(ReferenceEqualityComparer.Instance)
            .ToArray();
        Assert.NotNull(Assert.Single(buffers));
        Assert.Equal(
            new IntakePdfReading("uploaded letterheaded-report.pdf", IsRoot: true, PageCount: 10, HasTextLayer: true),
            Assert.Single(result.PdfReadings));
    }

    /// <summary>
    /// #3142: a photo sheet whose sender's file held each photograph twice
    /// prints the same photographs on both of its pages, in another order.
    /// Read by the real reader, the sheet that lists its photographs by file
    /// name keeps every placement; the same PDF listing none is no photo
    /// sheet, and the every-page test keeps none. Both hold as well when the
    /// PDF stores each picture as two strips, neither of them a photograph by
    /// itself: the pictures are joined before the every-page test, so a sheet's
    /// photographs are kept and art repeated on every page of another document
    /// is still letterhead art.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task APhotoSheetKeepsThePhotographsItPrintsOnBothPages(bool listsFileNames, bool asStrips)
    {
        const int left = 60;
        const int right = 320;
        var first = PhotographPixels(41);
        var second = PhotographPixels(42);
        var result = await ReadAsync(new TestEmail(
            "repair-images.pdf",
            "application/pdf",
            BuildPdf(
                new PdfFixturePage(
                    PhotoSheetPage(1, listsFileNames),
                    [.. SheetPhotograph(first, left, asStrips), .. SheetPhotograph(second, right, asStrips)]),
                new PdfFixturePage(
                    PhotoSheetPage(2, listsFileNames),
                    [.. SheetPhotograph(second, left, asStrips), .. SheetPhotograph(first, right, asStrips)]))));

        var retained = InstructionEvidenceImages
            .RetentionCandidates(result, VehicleCaptureImages.Designate(result))
            .Where(candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();

        var pictures = result.AssetCandidates.Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage).ToArray();
        Assert.Equal(4, pictures.Length);
        Assert.All(pictures, picture => Assert.Equal(PhotoHeight, picture.HeightPixels));
        if (listsFileNames)
        {
            Assert.Equal(4, retained.Length);
        }
        else
        {
            Assert.Empty(retained);
        }
    }

    /// <summary>One photograph of a sheet, stored whole or as two strips of its rows.</summary>
    private static PdfFixtureImage[] SheetPhotograph(byte[] rgb, int x, bool asStrips)
    {
        const string samples = "/ColorSpace /DeviceRGB /BitsPerComponent 8";
        if (!asStrips)
        {
            return [new(PhotoWidth, PhotoHeight, $"{samples} /Filter /DCTDecode", Jpeg(rgb), $"100 0 0 141 {x} 500")];
        }

        const int upperRows = 150;
        const int upperBytes = upperRows * PhotoWidth * 3;
        return
        [
            new(PhotoWidth, upperRows, samples, rgb[..upperBytes], $"100 0 0 71 {x} 570"),
            new(PhotoWidth, PhotoHeight - upperRows, samples, rgb[upperBytes..], $"100 0 0 70 {x} 500")
        ];
    }

    private static string PhotoSheetPage(int page, bool listsFileNames) => listsFileNames
        ? $"Our Ref: Your Ref: EHR000001 Page {page} AB12 CDE - IMAGE 1.jpg AB12 CDE - IMAGE 2.jpg AB12 CDE - IMAGE 3.jpg AB12 CDE - IMAGE 4.jpg"
        : $"Our Ref: Your Ref: EHR000001 Page {page} of the repair images sent with the inspection request for this vehicle today";

    /// <summary>
    /// #1493: an e-mail's PDF attachment is stated whatever its media
    /// type says, the reader's own test, and a PDF of photographs alone states
    /// no text layer.
    /// </summary>
    [Fact]
    public async Task AnAttachedPdfIsStatedWithoutATextLayer()
    {
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MimeKit.MailboxAddress("Intake", "intake@example.test"));
        message.Subject = "Vehicle images";
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart("plain") { Text = "Images attached." },
            new MimeKit.MimePart("application", "octet-stream")
            {
                FileName = "VD IMAGES.pdf",
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(BuildPdf(
                    new PdfFixturePage(null, RawRgbImage(PhotoWidth, PhotoHeight, PhotographPixels(32))))))
            }
        };
        using var serialized = new MemoryStream();
        message.WriteTo(serialized);

        var result = await ReadAsync(new TestEmail("images.eml", "message/rfc822", serialized.ToArray()));

        var reading = Assert.Single(result.PdfReadings);
        Assert.False(reading.IsRoot);
        Assert.Equal(1, reading.PageCount);
        Assert.False(reading.HasTextLayer);
        Assert.EndsWith("VD IMAGES.pdf", reading.SourceLabel, StringComparison.Ordinal);
    }

    /// <summary>
    /// #1693: the photograph rule judges an attached and an inline image on
    /// the same facts as an embedded one, so the reader measures every image
    /// and fingerprints it. One picture sent twice in two encodings keeps
    /// nearly the same fingerprint.
    /// </summary>
    [Fact]
    public async Task EveryAttachedAndInlineImageIsMeasuredAndFingerprinted()
    {
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MimeKit.MailboxAddress("Intake", "intake@example.test"));
        message.Subject = "Vehicle images";
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart("plain") { Text = "Images attached and below." },
            new MimeKit.MimePart("image", "jpeg")
            {
                FileName = "damage.jpg",
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(Picture(SKEncodedImageFormat.Jpeg)))
            },
            new MimeKit.MimePart("image", "png")
            {
                FileName = "image001.png",
                ContentId = "image001@example.test",
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Inline),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(Picture(SKEncodedImageFormat.Png)))
            }
        };
        using var serialized = new MemoryStream();
        message.WriteTo(serialized);

        var result = await ReadAsync(new TestEmail("images.eml", "message/rfc822", serialized.ToArray()));

        var attached = Assert.Single(result.AssetCandidates, asset => asset.Kind == IntakeAssetKind.Attachment);
        var inline = Assert.Single(result.AssetCandidates, asset => asset.Kind == IntakeAssetKind.InlineImage);
        foreach (var image in new[] { attached, inline })
        {
            Assert.Equal(640, image.WidthPixels);
            Assert.Equal(480, image.HeightPixels);
            Assert.NotNull(image.Fingerprint);
        }

        Assert.InRange(
            System.Numerics.BitOperations.PopCount(attached.Fingerprint!.Value ^ inline.Fingerprint!.Value),
            0,
            4);
    }

    /// <summary>
    /// U76 on the hosted test instance: an
    /// instruction letter sent as a .docx whose header lays its letterhead
    /// behind the text. The reader states where each picture sits, and that
    /// the source carries a Word document, and decides nothing itself:
    /// retention drops the header picture and keeps the one in the body. A
    /// Word document that is itself the source is not one a source carries.
    /// </summary>
    [Fact]
    public async Task AWordDocumentsHeaderPictureIsStatedAndOnlyItsBodyPictureIsKept()
    {
        var word = BuildDocxWithHeaderAndBodyPictures(
            Picture(SKEncodedImageFormat.Png),
            Picture(SKEncodedImageFormat.Jpeg));
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MimeKit.MailboxAddress("Intake", "intake@example.test"));
        message.Subject = "Instructing repairs";
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart("plain") { Text = "See attached" },
            new MimeKit.MimePart("application", "vnd.openxmlformats-officedocument.wordprocessingml.document")
            {
                FileName = "Instructing_Repairer.docx",
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(word))
            }
        };
        using var serialized = new MemoryStream();
        message.WriteTo(serialized);

        var mailed = await ReadAsync(new TestEmail("letter.eml", "message/rfc822", serialized.ToArray()));
        var uploaded = await ReadAsync(new TestEmail(
            "Instructing_Repairer.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            word));

        Assert.True(mailed.CarriesWordDocument);
        Assert.False(uploaded.CarriesWordDocument);
        foreach (var result in new[] { mailed, uploaded })
        {
            var pictures = result.AssetCandidates
                .Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage)
                .ToArray();
            var header = Assert.Single(pictures, picture => picture.InHeaderOrFooter);
            var body = Assert.Single(pictures, picture => !picture.InHeaderOrFooter);
            Assert.Equal("image/png", header.MediaType);
            Assert.Equal("image/jpeg", body.MediaType);
            Assert.All(pictures, picture =>
            {
                Assert.Equal(640, picture.WidthPixels);
                Assert.Equal(480, picture.HeightPixels);
            });
            Assert.Same(
                body,
                Assert.Single(
                    InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result)),
                    candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage));
        }
    }

    /// <summary>
    /// A Word letter with one picture in its header and another in its body,
    /// each placed as Word places a picture: a drawing whose blip names the
    /// image part by relationship.
    /// </summary>
    private static byte[] BuildDocxWithHeaderAndBodyPictures(byte[] headerPicture, byte[] bodyPicture)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(
            stream,
            WordprocessingDocumentType.Document,
            autoSave: true))
        {
            var main = document.AddMainDocumentPart();
            var bodyImage = main.AddNewPart<ImagePart>("image/jpeg");
            using (var content = new MemoryStream(bodyPicture))
            {
                bodyImage.FeedData(content);
            }

            main.Document = new Document(new Body(
                new Paragraph(new Run(new Text("Instructing repairer"))),
                PictureParagraph(main.GetIdOfPart(bodyImage))));

            var header = main.AddNewPart<HeaderPart>();
            var headerImage = header.AddNewPart<ImagePart>("image/png");
            using (var content = new MemoryStream(headerPicture))
            {
                headerImage.FeedData(content);
            }

            header.Header = new Header(PictureParagraph(header.GetIdOfPart(headerImage)));
        }

        return stream.ToArray();
    }

    private static Paragraph PictureParagraph(string relationshipId) =>
        new(new Run(new Drawing(
            new DocumentFormat.OpenXml.Drawing.Wordprocessing.Inline(
                new DocumentFormat.OpenXml.Drawing.Graphic(
                    new DocumentFormat.OpenXml.Drawing.GraphicData(
                        new DocumentFormat.OpenXml.Drawing.Pictures.Picture(
                            new DocumentFormat.OpenXml.Drawing.Pictures.BlipFill(
                                new DocumentFormat.OpenXml.Drawing.Blip { Embed = relationshipId })))
                    {
                        Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture"
                    })))));

    /// <summary>A 640x480 picture: a left-to-right gradient crossed by a dark band.</summary>
    private static byte[] Picture(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(640, 480, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var y = 0; y < 480; y++)
        {
            for (var x = 0; x < 640; x++)
            {
                var shade = (byte)(x * 255 / 639);
                bitmap.SetPixel(x, y, Math.Abs(x - y) < 80 ? new SKColor(20, 20, 20) : new SKColor(shade, shade, shade));
            }
        }

        using var encoded = bitmap.Encode(format, 90);
        return encoded.ToArray();
    }

    private static string ReadableReportPage(int page) =>
        $"Engineer report page {page} of ten, printed with enough words to be a readable text layer for intake review today";

    /// <summary>
    /// Issue #989: a photograph filling a page whose image PdfPig hands over as
    /// neither a JPEG nor a PNG is read by the third decode path, kept as an
    /// image and not sent to OCR.
    /// </summary>
    [Theory]
    [InlineData(FallbackJpeg, "image/jpeg")]
    [InlineData(FallbackPng, "image/png")]
    public async Task AFullPagePhotographOnlyTheFallbackCanDecodeIsKeptAndNotSentToOcr(
        string fallback,
        string mediaType)
    {
        var result = await ReadAsync(new TestEmail(
            "photographs.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, FallbackOnlyImage(fallback, PhotographPixels(12), FullPage)))));

        var photograph = Assert.Single(result.AssetCandidates);
        Assert.Equal(IntakeAssetKind.EmbeddedImage, photograph.Kind);
        Assert.Equal(mediaType, photograph.MediaType);
        Assert.Equal(PhotoWidth, photograph.WidthPixels);
        Assert.Equal(PhotoHeight, photograph.HeightPixels);
        using var decoded = SKBitmap.Decode(photograph.Content.Span);
        Assert.NotNull(decoded);
        Assert.Equal(PhotoWidth, decoded.Width);
        Assert.Equal(PhotoHeight, decoded.Height);
        Assert.Empty(result.ScannedPdfPages);
        Assert.False(result.RequiresOcr);
        Assert.Contains(result.Issues, issue => issue.Code == "scan-page-photograph");
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "pdf-image-decode-failure");
    }

    /// <summary>
    /// The same page in paper white is a scanned document page: the recovered
    /// raster, or as JPEG 2000 the page drawn small, is measured, and the page
    /// goes to OCR and keeps no image.
    /// </summary>
    [Theory]
    [InlineData(FallbackJpeg)]
    [InlineData(FallbackPng)]
    [InlineData(FallbackJpx)]
    public async Task AScannedPageOnlyTheFallbackCanDecodeStillGoesToOcrWithAMeasurement(string fallback)
    {
        var result = await ReadAsync(new TestEmail(
            "scan.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, FallbackOnlyImage(fallback, PaperWhitePixels(), FullPage)))));

        var candidate = Assert.Single(result.ScannedPdfPages);
        Assert.Equal(1, candidate.PageNumber);
        Assert.Empty(result.AssetCandidates);
        var verdict = Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
        Assert.Contains("(near-white ", verdict.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// A full-page raster the third path cannot read either keeps today's
    /// path: a document page, unmeasured, that goes to OCR.
    /// </summary>
    [Fact]
    public async Task AFullPageRasterTheFallbackAlsoRefusesStaysADocumentPage()
    {
        var result = await ReadAsync(new TestEmail(
            "scan.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, UnreadableImage(FullPage)))));

        var candidate = Assert.Single(result.ScannedPdfPages);
        Assert.Equal(1, candidate.PageNumber);
        Assert.Empty(result.AssetCandidates);
        var verdict = Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
        Assert.Equal(
            "uploaded scan.pdf, page 1 is a full-page raster read as a scanned document page "
            + "(raster not decodable, read as a document page); it keeps no image and goes to OCR.",
            verdict.Reason);
    }

    /// <summary>
    /// On a page with readable text each image stands alone: the one the third
    /// path reads is kept, the one it cannot is named in its own issue.
    /// </summary>
    [Fact]
    public async Task OnAReadablePageTheFallbackKeepsWhatItRecoversAndReportsWhatItCannot()
    {
        var result = await ReadAsync(new TestEmail(
            "letter.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                "This instruction letter carries a photograph of the damage and a second picture beneath its text.",
                FallbackOnlyImage(FallbackJpeg, PhotographPixels(13), "100 0 0 100 20 20"),
                UnreadableImage("100 0 0 100 200 20")))));

        Assert.Empty(result.ScannedPdfPages);
        var recovered = Assert.Single(result.AssetCandidates);
        Assert.Equal("page-1-image-1.jpg", recovered.FileName);
        var failure = Assert.Single(result.Issues, issue => issue.Code == "pdf-image-decode-failure");
        Assert.Equal(
            "uploaded letter.pdf, page 1, image 2 could not be converted to a reviewable image stream.",
            failure.Reason);
    }

    /// <summary>
    /// A photograph filling the page as JPEG 2000, which no
    /// decode path hands over, is drawn as its page at the raster's own size,
    /// kept as a JPEG and not sent to OCR. The reader version names the
    /// engine that drew it.
    /// </summary>
    [Fact]
    public async Task AFullPageJpeg2000PhotographIsDrawnAsItsPageAndKept()
    {
        var result = await ReadAsync(new TestEmail(
            "photographs.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, Jpeg2000Photograph(FullPage)))));

        var photograph = Assert.Single(result.AssetCandidates);
        Assert.Equal(IntakeAssetKind.EmbeddedImage, photograph.Kind);
        Assert.Equal("image/jpeg", photograph.MediaType);
        Assert.Equal(Jpeg2000PhotoWidth, photograph.WidthPixels);
        Assert.Equal(Jpeg2000PhotoHeight, photograph.HeightPixels);
        using var decoded = SKBitmap.Decode(photograph.Content.Span);
        Assert.NotNull(decoded);
        Assert.Equal(Jpeg2000PhotoWidth, decoded.Width);
        Assert.Equal(Jpeg2000PhotoHeight, decoded.Height);
        Assert.Empty(result.ScannedPdfPages);
        Assert.False(result.RequiresOcr);
        Assert.Contains(result.Issues, issue => issue.Code == "scan-page-photograph");
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "pdf-image-decode-failure");
        Assert.Contains(PdfPageRasteriser.Version, result.ReaderVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// A JPEG 2000 raster that PDFium is not given, because its own header
    /// declares a size other than its image dictionary's, or that draws
    /// nothing, because its data is cut off after the header, keeps today's
    /// path: an unmeasured document page that goes to OCR.
    /// </summary>
    [Theory]
    [InlineData("other-size")]
    [InlineData("cut-off")]
    public async Task AFullPageJpeg2000RasterThatIsNotDrawnStaysAnUnmeasuredDocumentPage(string stream)
    {
        var photograph = Convert.FromBase64String(Jpeg2000PhotographFile);
        var image = stream == "other-size"
            ? Jpeg2000Image(PhotoWidth, PhotoHeight, photograph, FullPage)
            : Jpeg2000Image(Jpeg2000PhotoWidth, Jpeg2000PhotoHeight, photograph[..160], FullPage);
        var result = await ReadAsync(new TestEmail(
            "scan.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, image))));

        Assert.Single(result.ScannedPdfPages);
        Assert.Empty(result.AssetCandidates);
        var verdict = Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
        Assert.Equal(
            "uploaded scan.pdf, page 1 is a full-page raster read as a scanned document page "
            + "(raster not decodable, read as a document page); it keeps no image and goes to OCR.",
            verdict.Reason);
    }

    /// <summary>
    /// Text PDFs are untouched: a JPEG 2000 photograph
    /// on a page with readable text is not drawn; it is named in its own
    /// issue as before.
    /// </summary>
    [Fact]
    public async Task AJpeg2000ImageOnAReadablePageFollowsTheScopeRuling()
    {
        var result = await ReadAsync(new TestEmail(
            "letter.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                "This instruction letter carries a photograph of the damage and a second picture beneath its text.",
                Jpeg2000Photograph("100 0 0 100 20 20")))));

        Assert.Empty(result.ScannedPdfPages);
        Assert.Empty(result.AssetCandidates);
        var failure = Assert.Single(result.Issues, issue => issue.Code == "pdf-image-decode-failure");
        Assert.Equal(
            "uploaded letter.pdf, page 1, image 1 could not be converted to a reviewable image stream.",
            failure.Reason);
    }

    /// <summary>
    /// No pixel total runs across pictures: page one declares 99.5 million
    /// pixels, and page two's 840 by 1188 photograph, past 100 million
    /// together, is still drawn as its page and kept.
    /// </summary>
    [Fact]
    public async Task AJpeg2000PhotographAfterPicturesPastOneHundredMillionPixelsIsDrawnAndKept()
    {
        var result = await ReadAsync(new TestEmail(
            "report.pdf",
            "application/pdf",
            BuildPdf(
                new PdfFixturePage(
                    "First page of the report",
                    Jpeg2000Image(10_000, 9_950, new byte[64], "100 0 0 100 20 20")),
                new PdfFixturePage(null, Jpeg2000Photograph(FullPage)))));

        Assert.False(result.IsIncomplete);
        Assert.False(result.ImageBudgetStopped);
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Single(result.Issues, issue => issue.Code == "scan-page-photograph");
        var photograph = Assert.Single(result.AssetCandidates);
        Assert.Equal(2, photograph.PageNumber);
        Assert.Equal("image/jpeg", photograph.MediaType);
    }

    /// <summary>
    /// Operator, 29 December 2026: "Remove the total altogether". Three
    /// pictures of 36 million pixels each are all taken out.
    /// </summary>
    [Fact]
    public async Task APdfWhosePicturesTotalOverOneHundredMillionPixelsHasEveryPictureTakenOut()
    {
        var pictures = Enumerable.Range(1, 3)
            .Select(seed => new PdfFixtureImage(
                6_000,
                6_000,
                "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                Jpeg(PhotographPixels(seed)),
                $"100 0 0 100 {seed * 120} 20"))
            .ToArray();

        var result = await ReadAsync(new TestEmail(
            "photographs.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage("Three photographs of the vehicle", pictures))));

        Assert.False(result.ImageBudgetStopped);
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Equal(3, result.AssetCandidates.Count(asset => asset.Kind == IntakeAssetKind.EmbeddedImage));
    }

    /// <summary>
    /// The bound on one picture holds for a JPEG too, whose bytes are taken
    /// out without being decoded.
    /// </summary>
    [Fact]
    public async Task AJpegDeclaredOverOneHundredMillionPixelsIsNotTakenOut()
    {
        var result = await ReadAsync(new TestEmail(
            "photographs.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                "One photograph of the vehicle",
                new PdfFixtureImage(
                    10_001,
                    10_000,
                    "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                    Jpeg(PhotographPixels(1)),
                    "100 0 0 100 20 20")))));

        Assert.True(result.ImageBudgetStopped);
        var limit = Assert.Single(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Equal("uploaded photographs.pdf expands beyond the safe decoded-image pixel limit.", limit.Reason);
        Assert.Empty(result.AssetCandidates);
    }

    /// <summary>
    /// A full-page picture over the bound on one picture, in a form that would
    /// be converted to a PNG, is not converted: its page goes to OCR.
    /// </summary>
    [Fact]
    public async Task AFullPagePictureOverOneHundredMillionPixelsIsNotConvertedAndGoesToOcr()
    {
        // One white bit a pixel, each row padded to a whole byte.
        var white = new byte[1_251 * 10_000];
        Array.Fill(white, (byte)0xff);

        var result = await ReadAsync(new TestEmail(
            "scan.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, new PdfFixtureImage(
                10_001,
                10_000,
                "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /FlateDecode",
                Deflate(white),
                FullPage)))));

        var candidate = Assert.Single(result.ScannedPdfPages);
        Assert.Equal(1, candidate.PageNumber);
        Assert.Empty(result.AssetCandidates);
        Assert.False(result.ImageBudgetStopped);
        Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
    }

    /// <summary>
    /// PDFium draws every picture on a page, so one picture over the bound
    /// leaves the page undrawn, however small it is placed beside the
    /// full-page photograph.
    /// </summary>
    [Fact]
    public async Task APageHoldingAPictureOverOneHundredMillionPixelsIsNotDrawn()
    {
        var result = await ReadAsync(new TestEmail(
            "photographs.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Jpeg2000Photograph(FullPage),
                new PdfFixtureImage(
                    10_001,
                    10_000,
                    "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
                    Jpeg(PhotographPixels(1)),
                    "100 0 0 100 20 20")))));

        var candidate = Assert.Single(result.ScannedPdfPages);
        Assert.Equal(1, candidate.PageNumber);
        Assert.Empty(result.AssetCandidates);
        Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "scan-page-photograph");
    }

    /// <summary>
    /// #3151: "Microsoft: Print To PDF" stores one photograph as a stack of
    /// strips, none of them a photograph by itself. Strips that tile one
    /// rectangle become one picture at its full size, their rows in the order
    /// they stand on the page and not the order the PDF draws them in, on an
    /// upright page and a turned one, stored as samples or as JPEGs.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task APhotographStoredAsStripsIsReadAsOnePicture(bool jpeg, bool turned)
    {
        string[] placements = turned
            ? ["0 100 -47 0 147 300", "0 100 -47 0 194 300", "0 100 -47 0 241 300"]
            : ["100 0 0 47 60 594", "100 0 0 47 60 547", "100 0 0 47 60 500"];
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Blue, placements[2], jpeg),
                Strip(SKColors.Red, placements[0], jpeg),
                Strip(SKColors.Lime, placements[1], jpeg)))));

        var picture = Assert.Single(result.AssetCandidates);
        Assert.Equal(PhotoWidth, picture.WidthPixels);
        Assert.Equal(PhotoHeight, picture.HeightPixels);
        Assert.Equal("page-1-image-1.jpg", picture.FileName);
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(picture));
        using var decoded = SKBitmap.Decode(picture.Content.ToArray());
        Assert.Equal(PhotoWidth, decoded.Width);
        Assert.Equal(PhotoHeight, decoded.Height);
        var top = decoded.GetPixel(PhotoWidth / 2, StripHeight / 2);
        var middle = decoded.GetPixel(PhotoWidth / 2, StripHeight + (StripHeight / 2));
        var bottom = decoded.GetPixel(PhotoWidth / 2, (2 * StripHeight) + (StripHeight / 2));
        Assert.InRange(top.Red, 200, 255);
        Assert.InRange(top.Blue, 0, 55);
        Assert.InRange(middle.Green, 200, 255);
        Assert.InRange(middle.Red, 0, 55);
        Assert.InRange(bottom.Blue, 200, 255);
        Assert.InRange(bottom.Red, 0, 55);
    }

    /// <summary>
    /// Images that do not certainly make one picture are each judged alone:
    /// a gap between them (0.96 points, as "Microsoft: Print To PDF" left
    /// between three separate photographs stacked in one column), another
    /// width on the page or in pixels, or another colour space.
    /// </summary>
    [Theory]
    [InlineData("gap")]
    [InlineData("width-on-the-page")]
    [InlineData("width-in-pixels")]
    [InlineData("colour-space")]
    public async Task ImagesThatDoNotTileOneRectangleStayApart(string difference)
    {
        const string below = "100 0 0 47 60 547";
        var second = difference switch
        {
            "gap" => Strip(SKColors.Lime, "100 0 0 47 60 546.04"),
            "width-on-the-page" => Strip(SKColors.Lime, "90 0 0 47 60 547"),
            "width-in-pixels" => new PdfFixtureImage(
                PhotoWidth - 10,
                StripHeight,
                "/ColorSpace /DeviceRGB /BitsPerComponent 8",
                new byte[(PhotoWidth - 10) * StripHeight * 3],
                below),
            _ => new PdfFixtureImage(
                PhotoWidth,
                StripHeight,
                "/ColorSpace /DeviceGray /BitsPerComponent 8",
                new byte[PhotoWidth * StripHeight],
                below)
        };
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, Strip(SKColors.Red, "100 0 0 47 60 594"), second))));

        Assert.Equal(2, result.AssetCandidates.Count);
        Assert.All(result.AssetCandidates, candidate => Assert.Equal(StripHeight, candidate.HeightPixels));
        Assert.DoesNotContain(
            result.AssetCandidates,
            candidate => InstructionEvidenceImages.IsRetentionCandidate(candidate));
    }

    /// <summary>
    /// The printer writes the row two strips share into both and lays one over
    /// the other on the page. The joined picture holds that row once.
    /// </summary>
    [Fact]
    public async Task ARowTwoStripsShareIsCountedOnce()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "210 0 0 99 60 594"),
                Strip(SKColors.Lime, "210 0 0 99 60 496"),
                Strip(SKColors.Blue, "210 0 0 99 60 398")))));

        var picture = Assert.Single(result.AssetCandidates);
        Assert.Equal(PhotoWidth, picture.WidthPixels);
        Assert.Equal(PhotoHeight - 2, picture.HeightPixels);
    }

    /// <summary>
    /// The printer rounds each strip's place, here by up to half a row. The
    /// same photograph placed twice is still the same picture, because its
    /// strips share a row at every joint or at none.
    /// </summary>
    [Fact]
    public async Task APhotographPlacedTwiceIsTheSamePictureHoweverItsStripsAreRounded()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(
                new PdfFixturePage(
                    null,
                    Strip(SKColors.Red, "50.4 0 0 23.76 60 600"),
                    Strip(SKColors.Lime, "50.4 0 0 23.76 60 576.48"),
                    Strip(SKColors.Blue, "50.4 0 0 23.76 60 552.96")),
                new PdfFixturePage(
                    null,
                    Strip(SKColors.Red, "50.4 0 0 23.76 60 600"),
                    Strip(SKColors.Lime, "50.4 0 0 23.76 60 576.59"),
                    Strip(SKColors.Blue, "50.4 0 0 23.76 60 552.94")))));

        Assert.Equal(2, result.AssetCandidates.Count);
        Assert.All(result.AssetCandidates, candidate => Assert.Equal(PhotoHeight - 2, candidate.HeightPixels));
        Assert.Equal(
            result.AssetCandidates[0].Content.ToArray(),
            result.AssetCandidates[1].Content.ToArray());
    }

    /// <summary>Strips on two pages are never one picture, wherever they stand.</summary>
    [Fact]
    public async Task StripsOnTwoPagesStayApart()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(
                new PdfFixturePage(null, Strip(SKColors.Red, "100 0 0 47 60 594")),
                new PdfFixturePage(null, Strip(SKColors.Lime, "100 0 0 47 60 547")))));

        Assert.Equal([1, 2], result.AssetCandidates.Select(candidate => candidate.PageNumber!.Value));
        Assert.All(result.AssetCandidates, candidate => Assert.Equal(StripHeight, candidate.HeightPixels));
    }

    /// <summary>
    /// A stack holding a strip nothing reads is not joined: the strips that
    /// can be read stand alone and the other is named in its own issue.
    /// </summary>
    [Fact]
    public async Task AStackWithAnUnreadableStripIsLeftAsItIs()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "100 0 0 47 60 594"),
                new PdfFixtureImage(
                    PhotoWidth,
                    StripHeight,
                    "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode",
                    new byte[64],
                    "100 0 0 47 60 547"),
                Strip(SKColors.Blue, "100 0 0 47 60 500")))));

        Assert.Equal(
            ["page-1-image-1.png", "page-1-image-3.png"],
            result.AssetCandidates.Select(candidate => candidate.FileName));
        var failure = Assert.Single(result.Issues, issue => issue.Code == "pdf-image-decode-failure");
        Assert.Equal(
            "uploaded images.pdf, page 1, image 2 could not be converted to a reviewable image stream.",
            failure.Reason);
    }

    /// <summary>
    /// Whole photographs stacked with no gap fit together as strips do. They
    /// stay apart only when the joined picture would be no photograph: here
    /// three portrait ones of 210 by 297 would make one of 210 by 891, a ratio
    /// over 3. <see cref="LandscapePhotographsStackedWithNoGapAreJoinedWhenThePictureIsPhotographShaped"/>
    /// is the other case.
    /// </summary>
    [Fact]
    public async Task PortraitPhotographsStackedWithNoGapStayApartWhenThePictureWouldBeTooLong()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "100 0 0 141 60 594", height: PhotoHeight),
                Strip(SKColors.Lime, "100 0 0 141 60 453", height: PhotoHeight),
                Strip(SKColors.Blue, "100 0 0 141 60 312", height: PhotoHeight)))));

        Assert.Equal(
            ["page-1-image-1.png", "page-1-image-2.png", "page-1-image-3.png"],
            result.AssetCandidates.Select(candidate => candidate.FileName));
        Assert.All(result.AssetCandidates, candidate =>
        {
            Assert.Equal(PhotoHeight, candidate.HeightPixels);
            Assert.True(InstructionEvidenceImages.IsRetentionCandidate(candidate));
        });
    }

    /// <summary>
    /// Whole landscape photographs stacked with no gap are joined, because
    /// nothing tells them from strips and the joined picture is
    /// photograph-shaped: three of 1025 by 769 make one of 1025 by 2307, a
    /// ratio of 2.25.
    /// </summary>
    [Fact]
    public async Task LandscapePhotographsStackedWithNoGapAreJoinedWhenThePictureIsPhotographShaped()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "205 0 0 154 60 594", jpeg: true, height: 769, width: 1025),
                Strip(SKColors.Lime, "205 0 0 154 60 440", jpeg: true, height: 769, width: 1025),
                Strip(SKColors.Blue, "205 0 0 154 60 286", jpeg: true, height: 769, width: 1025)))));

        var picture = Assert.Single(result.AssetCandidates);
        Assert.Equal(1025, picture.WidthPixels);
        Assert.Equal(2307, picture.HeightPixels);
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(picture));
    }

    /// <summary>
    /// The rule asks whether any image of the stack is a photograph, not
    /// whether all are: three whole portrait ones with a thin image of the same
    /// width under them would join into a picture that is too long, so all four
    /// stay apart, and the thin one is no Image itself.
    /// </summary>
    [Fact]
    public async Task PortraitPhotographsWithAThinImageUnderThemStayApartWhenThePictureWouldBeTooLong()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "100 0 0 141 60 594", height: PhotoHeight),
                Strip(SKColors.Lime, "100 0 0 141 60 453", height: PhotoHeight),
                Strip(SKColors.Blue, "100 0 0 141 60 312", height: PhotoHeight),
                Strip(SKColors.Black, "100 0 0 10 60 302", height: 20)))));

        Assert.Equal(
            [PhotoHeight, PhotoHeight, PhotoHeight, 20],
            result.AssetCandidates.Select(candidate => candidate.HeightPixels!.Value));
        Assert.Equal(
            [true, true, true, false],
            result.AssetCandidates.Select(InstructionEvidenceImages.IsRetentionCandidate));
    }

    /// <summary>
    /// Two photographs whose own bytes just fit what is left of the 25 MB stay
    /// apart, because joined and encoded again they would not fit.
    /// </summary>
    [Fact]
    public async Task StackedPhotographsThatWouldNotFitTheImageBytesOnceJoinedStayApart()
    {
        PdfFixtureImage Photograph(byte[] jpeg, string placement) => new(
            PhotoWidth,
            PhotoHeight,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
            jpeg,
            placement);
        var first = Jpeg(PhotographPixels(1), quality: 10);
        var second = Jpeg(PhotographPixels(2), quality: 10);
        var earlier = Jpeg(PhotographPixels(3));
        Array.Resize(ref earlier, (25 * 1024 * 1024) - first.Length - second.Length);
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(
                new PdfFixturePage(null, Photograph(earlier, "100 0 0 141 60 500")),
                new PdfFixturePage(
                    null,
                    Photograph(first, "100 0 0 141 60 594"),
                    Photograph(second, "100 0 0 141 60 453")))));

        Assert.False(result.ImageBudgetStopped);
        Assert.Equal([1, 2, 2], result.AssetCandidates.Select(candidate => candidate.PageNumber!.Value));
        Assert.All(result.AssetCandidates, candidate => Assert.Equal(PhotoHeight, candidate.HeightPixels));
    }

    /// <summary>
    /// Two photographs that together pass the bound on one picture stay
    /// apart too, so the bound stops nothing.
    /// </summary>
    [Fact]
    public async Task StackedPhotographsOverOneHundredMillionPixelsTogetherStayApart()
    {
        PdfFixtureImage Photograph(int seed, string placement) => new(
            10_000,
            5_001,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
            Jpeg(PhotographPixels(seed)),
            placement);
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                "Two photographs of the vehicle",
                Photograph(1, "100 0 0 50 60 550"),
                Photograph(2, "100 0 0 50 60 500")))));

        Assert.False(result.ImageBudgetStopped);
        Assert.Equal(2, result.AssetCandidates.Count);
    }

    /// <summary>
    /// A band of a mid-sized photograph can be photograph-shaped by itself.
    /// The bands are still one picture, because that picture is one too.
    /// </summary>
    [Fact]
    public async Task PhotographShapedBandsOfOnePhotographAreJoined()
    {
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(SKColors.Red, "100 0 0 125 60 500", height: 250),
                Strip(SKColors.Blue, "100 0 0 120 60 380", height: 240)))));

        var picture = Assert.Single(result.AssetCandidates);
        Assert.Equal(PhotoWidth, picture.WidthPixels);
        Assert.Equal(490, picture.HeightPixels);
        Assert.True(InstructionEvidenceImages.IsRetentionCandidate(picture));
    }

    /// <summary>
    /// The bound on one picture is read on the joined size: four strips of
    /// 25,010,000 pixels are one picture over 100 million, refused as such.
    /// </summary>
    [Fact]
    public async Task AJoinedPictureOverOneHundredMillionPixelsIsNotTakenOut()
    {
        PdfFixtureImage QuarterOfThePicture(string placement) => new(
            10_000,
            2_501,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode",
            Jpeg(PhotographPixels(1)),
            placement);
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                "One photograph of the vehicle",
                QuarterOfThePicture("100 0 0 25 60 575"),
                QuarterOfThePicture("100 0 0 25 60 550"),
                QuarterOfThePicture("100 0 0 25 60 525"),
                QuarterOfThePicture("100 0 0 25 60 500")))));

        Assert.True(result.ImageBudgetStopped);
        var limit = Assert.Single(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Equal("uploaded images.pdf expands beyond the safe decoded-image pixel limit.", limit.Reason);
        Assert.Empty(result.AssetCandidates);
    }

    /// <summary>
    /// Joining stops before the PDF's 30 seconds are up, so it never costs the
    /// text. The clock shows 21 seconds gone from about the middle of six
    /// photographs' joining on. Which of them it reaches is not the point, so a
    /// check added to or taken from the reader does not fail this test: the
    /// ones joined by then stay joined and the rest stand as strips.
    /// </summary>
    [Fact]
    public async Task JoiningThatRunsShortOfTimeKeepsTheTextAndThePicturesAlreadyJoined()
    {
        const int photographs = 6;
        var result = await ReadAsync(
            new TestEmail(
                "images.pdf",
                "application/pdf",
                BuildPdf(
                    new PdfFixturePage(
                        "First page of the report",
                        [
                            .. Enumerable.Range(0, photographs).SelectMany(index => new[]
                            {
                                Strip(SKColors.Red, $"80 0 0 40 {20 + (index * 95)} 594"),
                                Strip(SKColors.Lime, $"80 0 0 40 {20 + (index * 95)} 554"),
                                Strip(SKColors.Blue, $"80 0 0 40 {20 + (index * 95)} 514")
                            })
                        ]),
                    new PdfFixturePage(
                        "Second page of the report",
                        Strip(SKColors.Red, "100 0 0 141 60 500", height: PhotoHeight)))),
            new ClockThatJumps(readingsBefore: 16, TimeSpan.FromSeconds(21)));

        Assert.False(result.IsIncomplete);
        Assert.True(result.ImageBudgetStopped);
        var limit = Assert.Single(result.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Equal("uploaded images.pdf exceeds the safe PDF processing time limit.", limit.Reason);
        Assert.Contains(result.Content, fragment =>
            fragment.SourceLabel == "uploaded images.pdf, page 1"
            && fragment.Text.Contains("First page of the report", StringComparison.Ordinal));
        Assert.Contains(result.Content, fragment =>
            fragment.SourceLabel == "uploaded images.pdf, page 2"
            && fragment.Text.Contains("Second page of the report", StringComparison.Ordinal));
        Assert.All(result.AssetCandidates, candidate => Assert.Equal(1, candidate.PageNumber));
        var heights = result.AssetCandidates.Select(candidate => candidate.HeightPixels!.Value).ToArray();
        var joined = heights.Count(height => height == PhotoHeight);
        Assert.InRange(joined, 1, photographs - 1);
        Assert.Equal(
            [
                .. Enumerable.Repeat(PhotoHeight, joined),
                .. Enumerable.Repeat(StripHeight, 3 * (photographs - joined))
            ],
            heights);
    }

    /// <summary>
    /// Strips that fill the page together are the page's one raster: paper
    /// white is a scanned page that goes to OCR and keeps no image, and a
    /// photograph is kept.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StripsThatFillThePageAreJudgedAsItsOneRaster(bool paperWhite)
    {
        var colour = paperWhite ? SKColors.White : SKColors.Maroon;
        var result = await ReadAsync(new TestEmail(
            "images.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(
                null,
                Strip(colour, "612 0 0 264 0 528"),
                Strip(colour, "612 0 0 264 0 264"),
                Strip(colour, "612 0 0 264 0 0")))));

        if (paperWhite)
        {
            Assert.Equal(1, Assert.Single(result.ScannedPdfPages).PageNumber);
            Assert.Empty(result.AssetCandidates);
        }
        else
        {
            Assert.Empty(result.ScannedPdfPages);
            Assert.Equal(PhotoHeight, Assert.Single(result.AssetCandidates).HeightPixels);
        }
    }

    private const int StripHeight = PhotoHeight / 3;

    /// <summary>A band of a photograph's rows, a third of them unless told, in one colour, as raw samples or as a JPEG.</summary>
    private static PdfFixtureImage Strip(
        SKColor colour,
        string placement,
        bool jpeg = false,
        int height = StripHeight,
        int width = PhotoWidth)
    {
        const string samples = "/ColorSpace /DeviceRGB /BitsPerComponent 8";
        if (!jpeg)
        {
            byte[] pixel = [colour.Red, colour.Green, colour.Blue];
            return new(
                width,
                height,
                samples,
                [.. Enumerable.Repeat(pixel, width * height).SelectMany(bytes => bytes)],
                placement);
        }

        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        bitmap.Erase(colour);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return new(width, height, $"{samples} /Filter /DCTDecode", encoded.ToArray(), placement);
    }

    /// <summary>
    /// A full-page JBIG2 raster is not given to PDFium, which decodes every
    /// region the stream declares: a black page that would draw as a
    /// photograph keeps today's path, an unmeasured document page that goes
    /// to OCR.
    /// </summary>
    [Fact]
    public async Task AFullPageJbig2RasterIsNotDrawnAndStaysAnUnmeasuredDocumentPage()
    {
        var result = await ReadAsync(new TestEmail(
            "scan.pdf",
            "application/pdf",
            BuildPdf(new PdfFixturePage(null, new PdfFixtureImage(
                PhotoWidth,
                PhotoHeight,
                "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode",
                Jbig2BlackPage,
                FullPage)))));

        var candidate = Assert.Single(result.ScannedPdfPages);
        Assert.Equal(1, candidate.PageNumber);
        var verdict = Assert.Single(result.Issues, issue => issue.Code == "scan-page-document");
        Assert.Equal(
            "uploaded scan.pdf, page 1 is a full-page raster read as a scanned document page "
            + "(raster not decodable, read as a document page); it keeps no image and goes to OCR.",
            verdict.Reason);
    }

    /// <summary>
    /// The full-size drawing proves its own page: where it draws nothing, as
    /// the page with no content here, it returns no JPEG rather than a blank
    /// white page, which the reader reads as an unmeasured document page that
    /// goes to OCR.
    /// </summary>
    [Fact]
    public void AFullSizeRenderThatDrawsNothingReturnsNoJpeg()
    {
        var blank = BuildPdf(new PdfFixturePage(null));

        Assert.Null(PdfPageRasteriser.RenderJpeg(blank, 0, 612, 792, 85));
    }

    private const string ForwardedBody =
        "Please see the instruction below.\r\n"
        + "\r\n"
        + "Regards\r\n"
        + "The forwarding desk\r\n"
        + "From: Original Sender <original@a-work-provider.example>\r\n"
        + "Sent: 01 May 2026 09:00\r\n"
        + "To: desk@collisionengineers.co.uk\r\n"
        + "Subject: Assessment instruction\r\n"
        + "\r\n"
        + "Claim Number: CLM-9001\r\n"
        + "Registration: AB12 CDE\r\n";

    [Fact]
    public async Task TheOuterSenderTheCurrentBodyAndTheQuotedHistoryStayThreeSeparateThings()
    {
        var email = IntakeTestEvidence.CreateEmail(
            "forwarded-instruction.eml",
            ForwardedBody,
            senderAddress: "desk@collisionengineers.co.uk",
            subject: "FW: Assessment instruction");

        var result = await ReadAsync(email);

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);

        // The transport envelope: who actually sent this message here.
        var transport = Assert.Single(
            result.TransportEvidence,
            evidence => evidence.Source == IntakeEvidenceSource.Sender
                && evidence.SenderIdentityKind == IntakeSenderIdentityKind.Transport);
        Assert.Equal("desk@collisionengineers.co.uk", transport.Value);

        // The original sender the forwarded header names is separate evidence,
        // and is not confused with the desk that forwarded it.
        var inlineOriginal = Assert.Single(
            result.TransportEvidence,
            evidence => evidence.SenderIdentityKind == IntakeSenderIdentityKind.InlineForwardedOriginal);
        Assert.Equal("original@a-work-provider.example", inlineOriginal.Value);

        var bodies = result.Content
            .Where(fragment => fragment.Source == IntakeEvidenceSource.EmailBody)
            .ToArray();
        Assert.Equal(2, bodies.Length);

        // The retained body is first and whole - it is the evidence - and says
        // where the message this sender wrote ends.
        var currentBody = bodies[0].Locator!;
        Assert.Equal(IntakeMessagePart.CurrentBody, currentBody.MessagePart);
        Assert.StartsWith("chars 0-", currentBody.Region!, StringComparison.Ordinal);
        Assert.Contains("Please see the instruction below.", bodies[0].Text, StringComparison.Ordinal);

        // The history quoted beneath it is its own fragment, and carries only
        // the quoted part.
        Assert.Equal(IntakeMessagePart.QuotedHistory, bodies[1].Locator!.MessagePart);
        Assert.EndsWith("quoted history", bodies[1].SourceLabel, StringComparison.Ordinal);
        Assert.StartsWith("From: Original Sender", bodies[1].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("The forwarding desk", bodies[1].Text, StringComparison.Ordinal);
        Assert.Contains("Claim Number: CLM-9001", bodies[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMessageWithNothingQuotedBeneathItHasOneBodyAndNoRegionToBound()
    {
        var email = IntakeTestEvidence.CreateEmail(
            "direct-instruction.eml",
            "Claim Number: CLM-9002\r\nRegistration: AB12 CDE\r\n");

        var result = await ReadAsync(email);

        var body = Assert.Single(
            result.Content,
            fragment => fragment.Source == IntakeEvidenceSource.EmailBody);
        Assert.Equal(IntakeMessagePart.CurrentBody, body.Locator!.MessagePart);
        Assert.Null(body.Locator.Region);
    }

    [Fact]
    public async Task AnAttachmentKeepsItsOwnIdentityAndIsNotFoldedIntoTheBody()
    {
        var attachment = BuildLabelledTableDocx();
        var email = IntakeTestEvidence.CreateEmail(
            "instruction-with-attachment.eml",
            "The instruction is attached.\r\n",
            attachments:
            [
                ("instruction.docx",
                    "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    attachment)
            ]);

        var result = await ReadAsync(email);

        var descriptor = Assert.Single(result.AttachmentRecords);
        Assert.Equal("instruction.docx", descriptor.FileName);
        Assert.Equal(
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            descriptor.MediaType);

        // The attachment's cells are read as the attachment's, labelled with the
        // file they came from, and not merged into the covering e-mail's body.
        var cells = result.Content
            .Where(fragment => fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
            .ToArray();
        Assert.NotEmpty(cells);
        Assert.All(cells, cell =>
            Assert.Contains("instruction.docx", cell.SourceLabel, StringComparison.Ordinal));
        Assert.All(
            result.Content.Where(fragment => fragment.Source == IntakeEvidenceSource.EmailBody),
            body => Assert.DoesNotContain("CLM-9003", body.Text, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAttachmentAssetIsOnlyTheDecodedBytes()
    {
        var photograph = Enumerable.Range(0, 700_000)
            .Select(index => (byte)((index * 31) ^ (index >> 8)))
            .ToArray();
        var email = IntakeTestEvidence.CreateEmail(
            "photograph-attachment.eml",
            "The photograph is attached.\r\n",
            attachments: [("photograph.jpg", "image/jpeg", photograph)]);

        var result = await ReadAsync(email);

        var descriptor = Assert.Single(result.AttachmentRecords);
        var asset = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "photograph.jpg");
        Assert.True(asset.Content.Span.SequenceEqual(photograph));

        // The asset is a view of the buffer the attachment was decoded into. That
        // buffer was sized from the encoded attachment, so it is no longer than
        // that: a stream left to grow would double past it.
        Assert.True(MemoryMarshal.TryGetArray(asset.Content, out var segment));
        Assert.Equal(photograph.Length, segment.Count);
        Assert.True(segment.Array!.Length <= descriptor.ContentLength);
    }

    [Fact]
    public async Task ALabelledTableIsReportedCellByCellBesideItsFlattenedText()
    {
        var result = await ReadAsync(new TestEmail(
            "instruction.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            BuildLabelledTableDocx()));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);

        // The flattened paragraph text is still there, unchanged in kind: the
        // cells are an addition, not a replacement.
        var flattened = Assert.Single(result.Content, fragment => fragment.Locator is null);
        Assert.Contains("CLM-9003", flattened.Text, StringComparison.Ordinal);

        var cells = result.Content
            .Where(fragment => fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
            .ToArray();
        Assert.Equal(
            ["T1R1C1", "T1R1C2", "T1R2C1", "T1R2C2"],
            cells.Select(cell => cell.Locator!.Cell));
        Assert.Equal(
            ["Claim Number", "Registration", "CLM-9003", "AB12 CDE"],
            cells.Select(cell => cell.Text));
        Assert.All(cells, cell => Assert.Equal(
            $"instruction.docx, table {cell.Locator!.Table} row {cell.Locator.Row} column {cell.Locator.Column}",
            cell.SourceLabel.Replace("uploaded ", string.Empty, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task TwoTablesAreCountedSeparatelySoACellNamesExactlyOnePlace()
    {
        var result = await ReadAsync(new TestEmail(
            "two-tables.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            BuildTwoTableDocx()));

        var cells = result.Content
            .Where(fragment => fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
            .ToArray();
        Assert.Equal(["T1R1C1", "T2R1C1"], cells.Select(cell => cell.Locator!.Cell));
        Assert.Equal(["First table", "Second table"], cells.Select(cell => cell.Text));
    }

    /// <summary>
    /// The legacy binary Word branch reports a table the way the RTF and Open
    /// XML branches already do: the flattened text unchanged, and the cells
    /// beside it. A paired label/value layout only keeps its party while the
    /// value stays attached to the column it was printed in.
    /// </summary>
    [Fact]
    public async Task ALegacyWordTableIsReportedCellByCellBesideItsFlattenedText()
    {
        const string document =
            "Assessment instruction\rClaim Number\u0007CLM-9004\u0007\u0007Registration\u0007AB12 CDE\u0007\u0007";
        var result = await ReadAsync(new TestEmail(
            "legacy-instruction.doc",
            "application/msword",
            WordBinaryFixture.CreateRawCfb([new(0, (uint)document.Length, 700, false, document)])));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.False(result.IsIncomplete);

        var flattened = Assert.Single(result.Content, fragment => fragment.Locator is null);
        Assert.Contains("CLM-9004", flattened.Text, StringComparison.Ordinal);

        var cells = result.Content
            .Where(fragment => fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
            .ToArray();
        Assert.Equal(
            ["T1R1C1", "T1R1C2", "T1R2C1", "T1R2C2"],
            cells.Select(cell => cell.Locator!.Cell));
        Assert.Equal(
            ["Claim Number", "CLM-9004", "Registration", "AB12 CDE"],
            cells.Select(cell => cell.Text));
        Assert.All(cells, cell => Assert.Equal(
            $"legacy-instruction.doc, table 1 row {cell.Locator!.Row} column {cell.Locator.Column}",
            cell.SourceLabel.Replace("uploaded ", string.Empty, StringComparison.Ordinal)));
    }

    /// <summary>
    /// A running letterhead is decoded and kept, and is not the body. Merged
    /// into it, the supplier printed in the header reads as the instructing
    /// party's address.
    /// </summary>
    [Fact]
    public async Task ALegacyWordHeaderIsItsOwnLabelledFragmentAndNeverJoinsTheBody()
    {
        const string body = "Claim Number: CLM-9005\r";
        const string header = "Collision Engineers, 1 Depot Road\r";
        var document = body + header + "\r";
        var result = await ReadAsync(new TestEmail(
            "letterheaded.doc",
            "application/msword",
            WordBinaryFixture.CreateRawCfb(
                [new(0, (uint)document.Length, 700, false, document)],
                [(uint)body.Length, 0, (uint)header.Length, 0, 0, 0, 0, 0])));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.False(result.IsIncomplete);

        var main = Assert.Single(result.Content, fragment => fragment.Locator is null);
        Assert.Contains("CLM-9005", main.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Collision Engineers", main.Text, StringComparison.Ordinal);

        var headerFragment = Assert.Single(
            result.Content,
            fragment => fragment.Locator?.Kind == IntakeLocatorKind.Region);
        Assert.Equal("word-header-story", headerFragment.Locator!.DocumentRole);
        Assert.Equal("header and footer text", headerFragment.Locator.Region);
        Assert.EndsWith("header and footer text", headerFragment.SourceLabel, StringComparison.Ordinal);
        Assert.Contains("Collision Engineers", headerFragment.Text, StringComparison.Ordinal);
    }

    private static readonly string[] RepeatedSingleBodyImage =
    [
        "media/image1.jpg",
        "media/image1.jpg",
        "https://example.test/external.jpg"
    ];
    private static readonly string[] SingleHeaderImage = ["media/image2.png"];
    private static readonly string[] RepeatedTwoBodyImages =
    [
        "media/image1.jpg",
        "media/image1.jpg",
        "media/image2.jpg",
        "media/image2.jpg"
    ];

    [Theory]
    [InlineData("doc", "Images.doc", "application/msword")]
    [InlineData("odt", "Images.odt", "application/vnd.oasis.opendocument.text")]
    public async Task AnOpenDocumentExtractsBodyPicturesOnceAndDropsStylesHeaderPictures(
        string key,
        string fileName,
        string mediaType)
    {
        Assert.False(string.IsNullOrEmpty(key));
        var bodyPicture = Picture(SKEncodedImageFormat.Jpeg);
        var headerPicture = Picture(SKEncodedImageFormat.Png);
        var odf = BuildOdfDocument(
            [
                ("media/image1.jpg", bodyPicture, "image/jpeg"),
                ("media/image2.png", headerPicture, "image/png")
            ],
            bodyText: "Synthetic OpenDocument body text",
            bodyImagePaths: RepeatedSingleBodyImage,
            headerImagePaths: SingleHeaderImage);
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MimeKit.MailboxAddress("Intake", "intake@example.test"));
        message.Subject = "OpenDocument photographs";
        var contentType = MimeKit.ContentType.Parse(mediaType);
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart("plain") { Text = "See attached" },
            new MimeKit.MimePart(contentType)
            {
                FileName = fileName,
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(odf))
            }
        };
        using var serialized = new MemoryStream();
        message.WriteTo(serialized);

        var mailed = await ReadAsync(new TestEmail("letter.eml", "message/rfc822", serialized.ToArray()));
        var uploaded = await ReadAsync(new TestEmail(fileName, mediaType, odf));

        Assert.True(mailed.CarriesWordDocument);
        Assert.False(uploaded.CarriesWordDocument);
        foreach (var result in new[] { mailed, uploaded })
        {
            Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
            Assert.Contains(
                result.Issues,
                issue => issue.Code == "doc-odf-engine"
                    && issue.Reason.EndsWith(
                        "OpenDocument text and internal images were read; external links were not opened.",
                        StringComparison.Ordinal));
            Assert.Contains(
                result.Content,
                fragment => fragment.Source == IntakeEvidenceSource.DocumentContent
                    && fragment.Text.Contains("Synthetic OpenDocument body text", StringComparison.Ordinal));

            var pictures = result.AssetCandidates
                .Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage)
                .ToArray();
            var header = Assert.Single(pictures, picture => picture.InHeaderOrFooter);
            var body = Assert.Single(pictures, picture => !picture.InHeaderOrFooter);
            Assert.Equal("image/png", header.MediaType);
            Assert.Equal("image/jpeg", body.MediaType);
            Assert.Equal("image1.jpg", body.FileName);
            Assert.All(pictures, picture =>
            {
                Assert.Equal(640, picture.WidthPixels);
                Assert.Equal(480, picture.HeightPixels);
                Assert.NotNull(picture.Fingerprint);
            });
            Assert.Same(
                body,
                Assert.Single(
                    InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result)),
                    candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage));
        }
    }

    [Fact]
    public async Task APhotoOnlyOpenDocumentNamedDocExtractsEachDistinctPictureOnce()
    {
        var first = MultiFormatFixture.Photograph(1, SKEncodedImageFormat.Jpeg);
        var second = MultiFormatFixture.Photograph(2, SKEncodedImageFormat.Jpeg);
        var odf = BuildOdfDocument(
            [
                ("media/image1.jpg", first, "image/jpeg"),
                ("media/image2.jpg", second, "image/jpeg")
            ],
            bodyText: null,
            bodyImagePaths: RepeatedTwoBodyImages);

        var result = await ReadAsync(new TestEmail("Images.doc", "application/msword", odf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.Empty(result.Content);
        var retained = InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result))
            .Where(candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();
        Assert.Equal(2, retained.Length);
        Assert.All(retained, photo =>
        {
            Assert.Equal("image/jpeg", photo.MediaType);
            Assert.Equal(640, photo.WidthPixels);
            Assert.Equal(480, photo.HeightPixels);
        });
    }

    private static readonly string[] CaseDistinctPicturePaths =
    [
        "Pictures/Front.jpg",
        "Pictures/front.jpg"
    ];
    private static readonly string[] ExpectedCaseDistinctFileNames = ["Front.jpg", "front.jpg"];
    private static readonly string[] SharedBudgetPicturePaths = ["media/shared.jpg"];
    private static readonly string[][] LabelledTwoColumnTable =
    [
        ["Clients Vehicle", "AB12 CDE"],
        ["Third Party Vehicle", "XY34 ZZZ"]
    ];

    [Fact]
    public async Task AnOpenDocumentExceedingPackageLimitsFailsStandaloneOdtAndMarksDocIncomplete()
    {
        var odf = BuildOdfDocument([], extraEmptyEntries: 513);

        var standaloneOdt = await ReadAsync(new TestEmail("too-many.odt", IntakeUploadFilePolicy.OdtMediaType, odf));
        Assert.Equal(IntakeSourceReadStatus.Unsupported, standaloneOdt.Status);
        Assert.Equal("intake_limit_exceeded", standaloneOdt.FailureCode);
        Assert.Equal(
            "The file is larger or more deeply nested than the processing limit allows.",
            standaloneOdt.FailureReason);

        var namedDoc = await ReadAsync(new TestEmail("too-many.doc", "application/msword", odf));
        Assert.Equal(IntakeSourceReadStatus.Readable, namedDoc.Status);
        Assert.True(namedDoc.IsIncomplete);
        Assert.Contains(namedDoc.Issues, issue => issue.Code == "intake_limit_exceeded");
    }

    [Theory]
    [InlineData("broken-xml", "<office:document-content><broken")]
    [InlineData("missing-text-body", "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\"/>")]
    public async Task ACorruptStandaloneOdtIsUnsupportedWithSourceReadFailure(
        string key,
        string rawContentXml)
    {
        Assert.False(string.IsNullOrEmpty(key));
        var odf = BuildOdfDocument([], rawContentXml: rawContentXml);

        var result = await ReadAsync(new TestEmail("corrupt.odt", IntakeUploadFilePolicy.OdtMediaType, odf));

        Assert.Equal(IntakeSourceReadStatus.Unsupported, result.Status);
        Assert.Equal("source_read_failure", result.FailureCode);
        Assert.Equal("uploaded corrupt.odt is corrupt or otherwise unreadable.", result.FailureReason);
    }

    [Fact]
    public async Task ACorruptAttachedOdtLeavesTheContainingMessageReadable()
    {
        var corruptOdt = BuildOdfDocument([], rawContentXml: "<office:document-content><broken");
        var message = new MimeKit.MimeMessage();
        message.From.Add(new MimeKit.MailboxAddress("Sender", "sender@example.test"));
        message.To.Add(new MimeKit.MailboxAddress("Intake", "intake@example.test"));
        message.Subject = "Corrupt ODT attachment";
        message.Body = new MimeKit.Multipart("mixed")
        {
            new MimeKit.TextPart("plain") { Text = "Message body still readable." },
            new MimeKit.MimePart(MimeKit.ContentType.Parse(IntakeUploadFilePolicy.OdtMediaType))
            {
                FileName = "corrupt.odt",
                ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
                ContentTransferEncoding = MimeKit.ContentEncoding.Base64,
                Content = new MimeKit.MimeContent(new MemoryStream(corruptOdt))
            }
        };
        using var serialized = new MemoryStream();
        message.WriteTo(serialized);

        var result = await ReadAsync(new TestEmail("letter.eml", "message/rfc822", serialized.ToArray()));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.True(result.CarriesWordDocument);
        Assert.Contains(
            result.Issues,
            issue => issue.Code == "unreadable-odf-file"
                && issue.Reason.EndsWith("is corrupt or otherwise unreadable.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACorruptOpenDocumentNamedDocKeepsLegacyFallback()
    {
        var odf = BuildOdfDocument([], rawContentXml: "<office:document-content><broken");

        var result = await ReadAsync(new TestEmail("corrupt.doc", "application/msword", odf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.Contains(
            result.Issues,
            issue => issue.Code == "unreadable-doc-file"
                && issue.Reason.EndsWith(
                    "could not be read as a legacy Word document and is retained for review.",
                    StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOpenDocumentKeepsCaseDistinctPictureNamesSeparate()
    {
        var upper = MultiFormatFixture.Photograph(1, SKEncodedImageFormat.Jpeg);
        var lower = MultiFormatFixture.Photograph(2, SKEncodedImageFormat.Jpeg);
        var odf = BuildOdfDocument(
            [
                ("Pictures/Front.jpg", upper, "image/jpeg"),
                ("Pictures/front.jpg", lower, "image/jpeg")
            ],
            bodyText: "Case-distinct photos",
            bodyImagePaths: CaseDistinctPicturePaths);

        var result = await ReadAsync(new TestEmail("case-distinct.odt", IntakeUploadFilePolicy.OdtMediaType, odf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        var pictures = result.AssetCandidates
            .Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();
        Assert.Equal(2, pictures.Length);
        Assert.Equal(ExpectedCaseDistinctFileNames, pictures.Select(picture => picture.FileName).ToArray());
        Assert.True(pictures[0].Content.Span.SequenceEqual(upper));
        Assert.True(pictures[1].Content.Span.SequenceEqual(lower));
        var retained = InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result))
            .Where(candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();
        Assert.Equal(2, retained.Length);
    }

    [Fact]
    public async Task AnOpenDocumentReadsHeaderFooterTextAndLocatedTableCellsWhileExcludingHeaderPictures()
    {
        var headerPicture = Picture(SKEncodedImageFormat.Png);
        var odf = BuildOdfDocument(
            [("media/image2.png", headerPicture, "image/png")],
            bodyText: "Instruction body",
            headerImagePaths: SingleHeaderImage,
            headerText: "Header Ref HDR-2677",
            footerText: "Footer Note FTR-2677",
            tableRows: LabelledTwoColumnTable);

        var result = await ReadAsync(new TestEmail("form.odt", IntakeUploadFilePolicy.OdtMediaType, odf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        var flattened = Assert.Single(
            result.Content,
            fragment => fragment.Source == IntakeEvidenceSource.DocumentContent && fragment.Locator is null);
        Assert.Contains("Instruction body", flattened.Text, StringComparison.Ordinal);
        Assert.Contains("Header Ref HDR-2677", flattened.Text, StringComparison.Ordinal);
        Assert.Contains("Footer Note FTR-2677", flattened.Text, StringComparison.Ordinal);

        var cells = result.Content
            .Where(fragment => fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
            .ToArray();
        Assert.Equal(4, cells.Length);
        Assert.Contains(cells, cell =>
            cell.Source == IntakeEvidenceSource.DocumentContent
            && cell.SourceLabel == "uploaded form.odt, table 1 row 1 column 1"
            && cell.Text == "Clients Vehicle"
            && cell.Locator == IntakeSourceLocator.ForCell(1, 1, 1));
        Assert.Contains(cells, cell =>
            cell.Source == IntakeEvidenceSource.DocumentContent
            && cell.SourceLabel == "uploaded form.odt, table 1 row 1 column 2"
            && cell.Text == "AB12 CDE"
            && cell.Locator == IntakeSourceLocator.ForCell(1, 1, 2));
        Assert.Contains(cells, cell =>
            cell.Source == IntakeEvidenceSource.DocumentContent
            && cell.SourceLabel == "uploaded form.odt, table 1 row 2 column 1"
            && cell.Text == "Third Party Vehicle"
            && cell.Locator == IntakeSourceLocator.ForCell(1, 2, 1));
        Assert.Contains(cells, cell =>
            cell.Source == IntakeEvidenceSource.DocumentContent
            && cell.SourceLabel == "uploaded form.odt, table 1 row 2 column 2"
            && cell.Text == "XY34 ZZZ"
            && cell.Locator == IntakeSourceLocator.ForCell(1, 2, 2));

        var headerAsset = Assert.Single(
            result.AssetCandidates,
            asset => asset.Kind == IntakeAssetKind.EmbeddedImage);
        Assert.True(headerAsset.InHeaderOrFooter);
        Assert.DoesNotContain(
            InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result)),
            candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage);
    }

    [Fact]
    public async Task AnOpenDocumentPartSharedByBodyAndHeaderCountsOnceAgainstPictureBudget()
    {
        var jpeg = Picture(SKEncodedImageFormat.Jpeg);
        var padded = new byte[14 * 1024 * 1024];
        jpeg.CopyTo(padded, 0);
        var odf = BuildOdfDocument(
            [("media/shared.jpg", padded, "image/jpeg")],
            bodyText: "Shared part budget check",
            bodyImagePaths: SharedBudgetPicturePaths,
            headerImagePaths: SharedBudgetPicturePaths);

        var result = await ReadAsync(new TestEmail("shared-budget.odt", IntakeUploadFilePolicy.OdtMediaType, odf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        var pictures = result.AssetCandidates
            .Where(asset => asset.Kind == IntakeAssetKind.EmbeddedImage)
            .ToArray();
        var body = Assert.Single(pictures, picture => !picture.InHeaderOrFooter);
        var header = Assert.Single(pictures, picture => picture.InHeaderOrFooter);
        Assert.Equal(padded.Length, body.Content.Length);
        Assert.Equal(body.Content, header.Content);
        Assert.Same(
            body,
            Assert.Single(
                InstructionEvidenceImages.RetentionCandidates(result, VehicleCaptureImages.Designate(result)),
                candidate => candidate.Kind == IntakeAssetKind.EmbeddedImage));
    }

    [Fact]
    public async Task APlainZipNamedDocStillFallsBackAsUnreadableLegacyWord()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("notes.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("not an OpenDocument file");
        }

        var result = await ReadAsync(new TestEmail("archive.doc", "application/msword", stream.ToArray()));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.Contains(result.Issues, issue => issue.Code == "unreadable-doc-file");
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "doc-odf-engine");
    }

    internal static byte[] BuildOdfDocument(
        IReadOnlyList<(string Path, byte[] Content, string MediaType)> media,
        string? bodyText = null,
        IReadOnlyList<string>? bodyImagePaths = null,
        IReadOnlyList<string>? headerImagePaths = null,
        string? rawContentXml = null,
        int extraEmptyEntries = 0,
        string? headerText = null,
        string? footerText = null,
        IReadOnlyList<IReadOnlyList<string>>? tableRows = null)
    {
        var hasStyles = headerImagePaths is { Count: > 0 }
            || !string.IsNullOrEmpty(headerText)
            || !string.IsNullOrEmpty(footerText);
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var mimetype = archive.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var mimeStream = mimetype.Open())
            {
                mimeStream.Write("application/vnd.oasis.opendocument.text"u8);
            }

            var manifestBuilder = new StringBuilder();
            manifestBuilder.Append(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                + "<manifest:manifest xmlns:manifest=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\">"
                + "<manifest:file-entry manifest:full-path=\"/\" manifest:media-type=\"application/vnd.oasis.opendocument.text\"/>"
                + "<manifest:file-entry manifest:full-path=\"content.xml\" manifest:media-type=\"text/xml\"/>");
            if (hasStyles)
            {
                manifestBuilder.Append(
                    "<manifest:file-entry manifest:full-path=\"styles.xml\" manifest:media-type=\"text/xml\"/>");
            }

            foreach (var (path, _, mediaType) in media)
            {
                manifestBuilder.Append("<manifest:file-entry manifest:full-path=\"");
                manifestBuilder.Append(path);
                manifestBuilder.Append("\" manifest:media-type=\"");
                manifestBuilder.Append(mediaType);
                manifestBuilder.Append("\"/>");
            }

            manifestBuilder.Append("</manifest:manifest>");
            WriteUtf8Entry(archive, "META-INF/manifest.xml", manifestBuilder.ToString());

            if (rawContentXml is not null)
            {
                WriteUtf8Entry(archive, "content.xml", rawContentXml);
            }
            else
            {
                var contentBuilder = new StringBuilder();
                contentBuilder.Append(
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                    + "<office:document-content"
                    + " xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\""
                    + " xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\""
                    + " xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\""
                    + " xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\""
                    + " xmlns:xlink=\"http://www.w3.org/1999/xlink\">"
                    + "<office:body><office:text>");
                if (!string.IsNullOrEmpty(bodyText))
                {
                    contentBuilder.Append("<text:p>");
                    contentBuilder.Append(bodyText);
                    contentBuilder.Append("</text:p>");
                }

                if (tableRows is { Count: > 0 })
                {
                    contentBuilder.Append("<table:table>");
                    foreach (var row in tableRows)
                    {
                        contentBuilder.Append("<table:table-row>");
                        foreach (var cell in row)
                        {
                            contentBuilder.Append("<table:table-cell><text:p>");
                            contentBuilder.Append(cell);
                            contentBuilder.Append("</text:p></table:table-cell>");
                        }

                        contentBuilder.Append("</table:table-row>");
                    }

                    contentBuilder.Append("</table:table>");
                }

                if (bodyImagePaths is not null)
                {
                    foreach (var path in bodyImagePaths)
                    {
                        contentBuilder.Append("<text:p><draw:frame><draw:image xlink:href=\"");
                        contentBuilder.Append(path);
                        contentBuilder.Append("\"/></draw:frame></text:p>");
                    }
                }

                contentBuilder.Append("</office:text></office:body></office:document-content>");
                WriteUtf8Entry(archive, "content.xml", contentBuilder.ToString());
            }

            if (hasStyles)
            {
                var stylesBuilder = new StringBuilder();
                stylesBuilder.Append(
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                    + "<office:document-styles"
                    + " xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\""
                    + " xmlns:style=\"urn:oasis:names:tc:opendocument:xmlns:style:1.0\""
                    + " xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\""
                    + " xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\""
                    + " xmlns:xlink=\"http://www.w3.org/1999/xlink\">"
                    + "<office:master-styles><style:master-page style:name=\"Standard\">");
                if (headerImagePaths is { Count: > 0 } || !string.IsNullOrEmpty(headerText))
                {
                    stylesBuilder.Append("<style:header>");
                    if (!string.IsNullOrEmpty(headerText))
                    {
                        stylesBuilder.Append("<text:p>");
                        stylesBuilder.Append(headerText);
                        stylesBuilder.Append("</text:p>");
                    }

                    if (headerImagePaths is not null)
                    {
                        foreach (var path in headerImagePaths)
                        {
                            stylesBuilder.Append("<text:p><draw:frame><draw:image xlink:href=\"");
                            stylesBuilder.Append(path);
                            stylesBuilder.Append("\"/></draw:frame></text:p>");
                        }
                    }

                    stylesBuilder.Append("</style:header>");
                }

                if (!string.IsNullOrEmpty(footerText))
                {
                    stylesBuilder.Append("<style:footer><text:p>");
                    stylesBuilder.Append(footerText);
                    stylesBuilder.Append("</text:p></style:footer>");
                }

                stylesBuilder.Append("</style:master-page></office:master-styles></office:document-styles>");
                WriteUtf8Entry(archive, "styles.xml", stylesBuilder.ToString());
            }

            foreach (var (path, content, _) in media)
            {
                var entry = archive.CreateEntry(path);
                using var entryStream = entry.Open();
                entryStream.Write(content);
            }

            for (var index = 0; index < extraEmptyEntries; index++)
            {
                WriteUtf8Entry(
                    archive,
                    "extra/entry-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".txt",
                    "x");
            }
        }

        return stream.ToArray();
    }

    private static void WriteUtf8Entry(ZipArchive archive, string path, string text)
    {
        var entry = archive.CreateEntry(path);
        using var entryStream = entry.Open();
        entryStream.Write(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public async Task AnOrdinaryRtfTabNeverAcquiresTableCellAuthority()
    {
        var rtf = Encoding.ASCII.GetBytes(
            @"{\rtf1\ansi Our Ref:\tab TJD/GRAHAM/S486562.001\par Date:\tab 05/05/26}");
        var result = await ReadAsync(new TestEmail(
            "tabbed.doc",
            "application/msword",
            rtf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.Contains(result.Content, fragment =>
            fragment.Text.Contains("TJD/GRAHAM/S486562.001", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Content, fragment =>
            fragment.Locator?.Kind == IntakeLocatorKind.TableCell);
    }

    [Fact]
    public async Task RtfTextCannotForgeReservedTableStructureMarkers()
    {
        var rtf = Encoding.ASCII.GetBytes(
            @"{\rtf1\ansi Before\u57600?Forged\u57601?Cell\u57602?After}");
        var result = await ReadAsync(new TestEmail(
            "unicode-markers.doc",
            "application/msword",
            rtf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.True(result.IsIncomplete);
        Assert.Contains(result.Issues, issue =>
            issue.Code == "doc-rtf-reserved-structure-text");
        Assert.Contains(result.Content, fragment =>
            fragment.Text.Contains("Forged", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Content, fragment =>
            fragment.Locator?.Kind == IntakeLocatorKind.TableCell);
    }

    [Fact]
    public async Task RtfQuotationControlsRetainTheirPrintedUnicodePunctuation()
    {
        var rtf = Encoding.ASCII.GetBytes(
            @"{\rtf1\ansi The client\rquote s vehicle and \lquote instruction\rquote were retained.}");
        var result = await ReadAsync(new TestEmail(
            "quotation.doc",
            "application/msword",
            rtf));

        Assert.False(result.IsIncomplete);
        Assert.Contains(result.Content, fragment =>
            fragment.Text.Contains("client’s vehicle and ‘instruction’", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MalformedRtfGroupsAreMarkedIncompleteAndCannotCreateCells()
    {
        var rtf = Encoding.ASCII.GetBytes(
            @"{\rtf1\ansi \trowd Our Ref:\cell VALUE\cell");
        var result = await ReadAsync(new TestEmail(
            "malformed.doc",
            "application/msword",
            rtf));

        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.True(result.IsIncomplete);
        Assert.Contains(result.Issues, issue => issue.Code == "doc-rtf-partial-extraction");
        Assert.DoesNotContain(result.Content, fragment =>
            fragment.Locator?.Kind == IntakeLocatorKind.TableCell);
    }

    [Fact]
    public async Task ReadingTheSameBytesTwiceProducesTheSameFragmentsAndLocators()
    {
        var source = new TestEmail(
            "instruction.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            BuildLabelledTableDocx());

        var bytesBeforeReading = Convert.ToHexStringLower(SHA256.HashData(source.Content));

        var first = await ReadAsync(source);
        var second = await ReadAsync(source);

        // Replay identity, asserted on the whole projection rather than on a
        // field at a time: the reader is the thing an operator's evidence trail
        // rests on, and a reading that drifted would break every locator
        // recorded before it.
        Assert.Equal(
            first.Content.Select(Fingerprint),
            second.Content.Select(Fingerprint));
        Assert.Equal(first.ReaderKey, second.ReaderKey);
        Assert.Equal(first.ReaderVersion, second.ReaderVersion);

        // The locators are anchored to these bytes, so reading twice must not
        // have consumed or altered them. What stood here compared one hash
        // expression with itself and could not fail.
        Assert.Equal(
            bytesBeforeReading,
            Convert.ToHexStringLower(SHA256.HashData(source.Content)));
    }

    [Fact]
    public async Task ACorruptDocumentIsRefusedRatherThanPartlyRead()
    {
        var result = await ReadAsync(new TestEmail(
            "corrupt.pdf",
            "application/pdf",
            [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37, 0x00, 0x01, 0x02, 0x03]));

        Assert.Equal(IntakeSourceReadStatus.Unsupported, result.Status);
        Assert.Equal("unreadable_pdf", result.FailureCode);
        Assert.Empty(result.Content);
        // Refused WITHOUT asking for OCR: an unreadable document is not a
        // scanned one, and sending it to a provider would be a guess.
        Assert.False(result.RequiresOcr);
        Assert.Empty(result.ScannedPdfPages);
    }

    private static string Fingerprint(IntakeContentFragment fragment) =>
        string.Join(
            '|',
            fragment.Source,
            fragment.SourceLabel,
            fragment.Text,
            fragment.Locator?.Kind.ToString() ?? "-",
            fragment.Locator?.Cell ?? "-",
            fragment.Locator?.FormField ?? "-",
            fragment.Locator?.Region ?? "-",
            fragment.Locator?.MessagePart.ToString() ?? "-");

    [Theory]
    [InlineData("video/mp4", "walkaround.mp4", "video/mp4")]
    [InlineData("video/quicktime", "walkaround.mov", "video/quicktime")]
    [InlineData("application/octet-stream", "walkaround.mov", "video/quicktime")]
    [InlineData("application/octet-stream", "walkaround.mp4", "video/mp4")]
    public async Task AnEmailedVideoIsRetainedAsAnAttachmentAsset(
        string declaredType,
        string fileName,
        string recordedType)
    {
        var video = Enumerable.Range(0, 4_096).Select(index => (byte)index).ToArray();
        var email = IntakeTestEvidence.CreateEmail(
            "video-attachment.eml",
            "The walkaround video is attached.\r\n",
            attachments: [(fileName, declaredType, video)]);

        var result = await ReadAsync(email);

        var asset = Assert.Single(result.AssetCandidates);
        Assert.Equal(fileName, asset.FileName);
        Assert.Equal(recordedType, asset.MediaType);
        Assert.Equal(IntakeAssetKind.Attachment, asset.Kind);
        Assert.True(asset.Content.Span.SequenceEqual(video));
        var descriptor = Assert.Single(result.AttachmentRecords);
        Assert.Equal(fileName, descriptor.FileName);
        Assert.Equal(declaredType, descriptor.MediaType);
        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task AZipOfPhotographsYieldsOneAttachmentAssetPerFile()
    {
        var first = MultiFormatFixture.Photograph(1);
        var second = MultiFormatFixture.Photograph(2);
        var archive = CreateArchive(("IMG_0001.jpg", first), ("Photos/IMG_0002.jpg", second));
        var email = IntakeTestEvidence.CreateEmail(
            "photos-archive.eml",
            "The photographs are in the attached archive.\r\n",
            attachments: [("photos.zip", "application/x-zip-compressed", archive)]);

        var result = await ReadAsync(email);

        var descriptor = Assert.Single(result.AttachmentRecords);
        Assert.Equal("photos.zip", descriptor.FileName);
        Assert.Equal(3, result.AssetCandidates.Count);
        var kept = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "photos.zip");
        Assert.Equal(IntakeUploadFilePolicy.ZipMediaType, kept.MediaType);
        var photographs = result.AssetCandidates.Where(candidate => candidate.FileName != "photos.zip").ToArray();
        Assert.Equal(2, photographs.Length);
        Assert.Equal("IMG_0001.jpg", photographs[0].FileName);
        Assert.Equal("IMG_0002.jpg", photographs[1].FileName);
        Assert.All(photographs, photograph =>
        {
            Assert.Equal(IntakeAssetKind.Attachment, photograph.Kind);
            Assert.NotNull(photograph.WidthPixels);
            Assert.NotNull(photograph.HeightPixels);
            Assert.NotNull(photograph.Fingerprint);
            Assert.StartsWith(
                "uploaded photos-archive.eml, attachment 1: photos.zip, entry ",
                photograph.SourceLabel,
                StringComparison.Ordinal);
        });
        Assert.Equal(first, photographs[0].Content.ToArray());
        Assert.Equal(second, photographs[1].Content.ToArray());
        Assert.Equal(IntakeSourceReadStatus.Readable, result.Status);
        Assert.False(result.IsIncomplete);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task AZipThatCannotBeOpenedIsKeptItselfAndNamed()
    {
        var email = IntakeTestEvidence.CreateEmail(
            "corrupt-archive.eml",
            "The archive is attached.\r\n",
            attachments:
            [
                ("letter.pdf", "application/pdf", IntakeTestEvidence.CreatePdf("Synthetic instruction letter")),
                ("broken.zip", "application/x-zip-compressed", "not a zip"u8.ToArray())
            ]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "broken.zip could not be opened: it may be password-protected or damaged; its files are not on the Case.",
            named.Reason);
        Assert.False(result.IsIncomplete);
        Assert.Equal(2, result.AssetCandidates.Count);
        var kept = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "broken.zip");
        Assert.Equal(IntakeUploadFilePolicy.ZipMediaType, kept.MediaType);
        Assert.Equal(2, result.AttachmentRecords.Count);
    }

    [Theory]
    [InlineData("files")]
    [InlineData("bytes")]
    public async Task AZipOverTheFileOrSizeBoundIsNotOpenedAndIsNamed(string bound)
    {
        var archive = bound == "files"
            ? CreateArchive(Enumerable.Range(1, 129)
                .Select(index => ($"note-{index}.txt", new byte[] { (byte)index }))
                .ToArray())
            : CreateArchive(("large.bin", new byte[30_000_000]));
        var email = IntakeTestEvidence.CreateEmail(
            "oversized-archive.eml",
            "The archive is attached.\r\n",
            attachments: [("bundle.zip", "application/zip", archive)]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "bundle.zip was not opened: it holds more files, or expands larger, than Pegasus opens.",
            named.Reason);
        var kept = Assert.Single(result.AssetCandidates);
        Assert.Equal("bundle.zip", kept.FileName);
        Assert.False(result.IsIncomplete);
    }

    [Fact]
    public async Task AnArchiveInsideAnArchiveIsKeptAsAFileAndNotOpened()
    {
        var inner = CreateArchive(("note.txt", "inside"u8.ToArray()));
        var outer = CreateArchive(("inner.zip", inner), ("photo.jpg", MultiFormatFixture.Photograph(3)));
        var email = IntakeTestEvidence.CreateEmail(
            "nested-archive.eml",
            "The archive is attached.\r\n",
            attachments: [("outer.zip", "application/zip", outer)]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues);
        Assert.Equal(IntakeEvidenceSignals.AttachmentNotKept, named.Code);
        Assert.Equal("outer.zip/inner.zip was not opened: it is an archive inside an archive.", named.Reason);
        Assert.Equal(3, result.AssetCandidates.Count);
        var nested = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "inner.zip");
        Assert.Equal(IntakeUploadFilePolicy.ZipMediaType, nested.MediaType);
        Assert.True(nested.Content.Span.SequenceEqual(inner));
        Assert.DoesNotContain(result.AssetCandidates, candidate => candidate.FileName == "note.txt");
        Assert.False(result.IsIncomplete);
    }

    [Fact]
    public async Task AnUnsupportedAttachmentIsNamedOnTheReading()
    {
        var email = IntakeTestEvidence.CreateEmail(
            "unsupported-attachment.eml",
            "The card is attached.\r\n",
            attachments:
            [
                ("sender.vcf", "text/vcard", "BEGIN:VCARD"u8.ToArray()),
                ("letter.pdf", "application/pdf", IntakeTestEvidence.CreatePdf("Synthetic instruction letter"))
            ]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal("sender.vcf was not kept: this file type is not read.", named.Reason);
        Assert.Equal("sender.vcf", result.AttachmentRecords[0].FileName);
        var letter = Assert.Single(result.AssetCandidates);
        Assert.Equal("letter.pdf", letter.FileName);
        Assert.False(result.IsIncomplete);
    }

    /// <summary>
    /// An archive kind Pegasus does not open is kept as it is and named with
    /// the operator's line for it, and the instruction beside it is read.
    /// </summary>
    [Theory]
    [InlineData("photos.rar", "application/x-rar-compressed", "application/x-rar-compressed")]
    [InlineData("photos.7z", "application/octet-stream", "application/x-7z-compressed")]
    [InlineData("archive.bin", "application/vnd.rar", "application/x-rar-compressed")]
    public async Task AnArchiveKindTheReaderDoesNotOpenIsKeptAsItselfAndNamed(
        string fileName,
        string declaredType,
        string recordedType)
    {
        var email = IntakeTestEvidence.CreateEmail(
            "unopened-archive.eml",
            "The archive is attached.\r\n",
            attachments:
            [
                ("letter.pdf", "application/pdf", IntakeTestEvidence.CreatePdf("Synthetic instruction letter")),
                (fileName, declaredType, "not opened by Pegasus"u8.ToArray())
            ]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            $"{fileName} was kept but not opened: Pegasus does not open this kind of archive.",
            named.Reason);
        var kept = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == fileName);
        Assert.Equal(recordedType, kept.MediaType);
        Assert.Equal(IntakeAssetKind.Attachment, kept.Kind);
        Assert.Contains(result.AssetCandidates, candidate => candidate.FileName == "letter.pdf");
        Assert.False(result.IsIncomplete);
    }

    [Fact]
    public async Task AnOutlookMessagesArchiveKindIsKeptAsItselfAndNamed()
    {
        var message = new MsgFileBuilder()
            .WithRootMessage(
                "IPM.Note",
                "Synthetic msg instruction",
                "Please see the attached instruction and archive.",
                senderSmtpAddress: "instructions@qdosassist.co.uk")
            .WithByValueAttachment(
                "letter.pdf", "application/pdf", IntakeTestEvidence.CreatePdf("Synthetic instruction letter"))
            .WithByValueAttachment("photos.rar", "application/octet-stream", "Rar!"u8.ToArray())
            .Build();

        var result = await ReadAsync(new("instruction.msg", "application/vnd.ms-outlook", message));

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "photos.rar was kept but not opened: Pegasus does not open this kind of archive.",
            named.Reason);
        var kept = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "photos.rar");
        Assert.Equal(IntakeUploadFilePolicy.RarMediaType, kept.MediaType);
        Assert.Contains(result.AssetCandidates, candidate => candidate.FileName == "letter.pdf");
        Assert.False(result.IsIncomplete);
    }

    /// <summary>
    /// A ZIP larger than what remains of the decoded budget is kept itself,
    /// under the per-file cap and outside that budget, and is not opened.
    /// </summary>
    [Fact]
    public async Task AZipWhoseOwnBytesPassTheRemainingBudgetIsStillKeptItself()
    {
        var incompressible = new byte[27_000_000];
        Random.Shared.NextBytes(incompressible);
        var email = IntakeTestEvidence.CreateEmail(
            "large-archive.eml",
            "The archive is attached.\r\n",
            attachments: [("bundle.zip", "application/zip", CreateArchive(("random.bin", incompressible)))]);

        var result = await ReadAsync(email);

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "bundle.zip was not opened: it holds more files, or expands larger, than Pegasus opens.",
            named.Reason);
        var kept = Assert.Single(result.AssetCandidates);
        Assert.Equal("bundle.zip", kept.FileName);
        Assert.Equal(IntakeUploadFilePolicy.ZipMediaType, kept.MediaType);
        Assert.False(result.IsIncomplete);
    }

    /// <summary>
    /// Every file of an archive counts towards the file bound, an empty one
    /// too, though an empty file is never kept.
    /// </summary>
    [Theory]
    [InlineData(127, true)]
    [InlineData(128, false)]
    public async Task EveryFileOfAnArchiveCountsTowardsTheFileBoundEmptyOnesToo(int emptyFiles, bool opened)
    {
        var entries = Enumerable.Range(1, emptyFiles)
            .Select(index => ($"empty-{index}.txt", Array.Empty<byte>()))
            .Append(("photo.jpg", MultiFormatFixture.Photograph(1)))
            .ToArray();
        var email = IntakeTestEvidence.CreateEmail(
            "empty-files-archive.eml",
            "The archive is attached.\r\n",
            attachments: [("photos.zip", "application/zip", CreateArchive(entries))]);

        var result = await ReadAsync(email);

        var archive = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "photos.zip");
        Assert.Equal(IntakeUploadFilePolicy.ZipMediaType, archive.MediaType);
        if (opened)
        {
            Assert.Empty(result.Issues);
            var photograph = Assert.Single(result.AssetCandidates, candidate => candidate.FileName == "photo.jpg");
            Assert.NotNull(photograph.WidthPixels);
            Assert.Equal(2, result.AssetCandidates.Count);
        }
        else
        {
            var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
            Assert.Equal(
                "photos.zip was not opened: it holds more files, or expands larger, than Pegasus opens.",
                named.Reason);
            Assert.Single(result.AssetCandidates);
        }

        Assert.False(result.IsIncomplete);
    }

    /// <summary>
    /// A video just under the cap is kept whole: its base64, wrapped at 76
    /// characters, encodes to more than the cap's worth of characters, so an
    /// estimate from the encoded length would refuse a file Pegasus keeps.
    /// </summary>
    [Fact]
    public async Task AVideoJustUnderTheCapIsKeptThoughItsWrappedBase64SuggestsOtherwise()
    {
        const long videoBytes = 99_000_000;

        var result = await ReadAsync(LargeVideoEmail(videoBytes, null));

        var video = Assert.Single(result.AssetCandidates);
        Assert.Equal("walkaround.mp4", video.FileName);
        Assert.Equal(videoBytes, video.Content.Length);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task AVideoJustOverTheCapIsNotKeptAndTheInstructionAfterItIsRead()
    {
        const long videoBytes = 100_000_002;
        var letter = IntakeTestEvidence.CreatePdf("Synthetic instruction letter");

        var result = await ReadAsync(LargeVideoEmail(videoBytes, ("letter.pdf", "application/pdf", letter)));

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "walkaround.mp4 was not kept: it is larger than the video Pegasus keeps.",
            named.Reason);
        var kept = Assert.Single(result.AssetCandidates);
        Assert.Equal("letter.pdf", kept.FileName);
        Assert.Equal(2, result.AttachmentRecords.Count);
        Assert.False(result.IsIncomplete);

        // The root message's display view names both files with the lengths
        // they decode to, which the reader measured rather than decoded again.
        Assert.Collection(
            result.RootEmail!.Attachments,
            video =>
            {
                Assert.Equal("walkaround.mp4", video.FileName);
                Assert.Equal(videoBytes, video.ContentLength);
            },
            instruction =>
            {
                Assert.Equal("letter.pdf", instruction.FileName);
                Assert.Equal(letter.Length, instruction.ContentLength);
            });
    }

    /// <summary>
    /// A quoted-printable video over the cap is passed over like a base64 one,
    /// and the root message's display view names it with the length it
    /// decodes to, which the reader counts from its encoded bytes: the display
    /// view takes a recorded length without reading the part again
    /// (<see cref="TheDisplayViewUsesARecordedLengthWithoutReadingThePartAgain"/>),
    /// so it never decodes the video past the cap.
    /// </summary>
    [Fact]
    public async Task AQuotedPrintableVideoOverTheCapIsMeasuredWithoutDecodingIt()
    {
        const long videoBytes = 100_000_002;
        var letter = IntakeTestEvidence.CreatePdf("Synthetic instruction letter");

        var result = await ReadAsync(LargeVideoEmail(
            videoBytes,
            ("letter.pdf", "application/pdf", letter),
            quotedPrintable: true));

        var named = Assert.Single(result.Issues, issue => issue.Code == IntakeEvidenceSignals.AttachmentNotKept);
        Assert.Equal(
            "walkaround.mp4 was not kept: it is larger than the video Pegasus keeps.",
            named.Reason);
        Assert.Equal("letter.pdf", Assert.Single(result.AssetCandidates).FileName);
        Assert.Collection(
            result.RootEmail!.Attachments,
            video =>
            {
                Assert.Equal("walkaround.mp4", video.FileName);
                Assert.Equal(videoBytes, video.ContentLength);
            },
            instruction => Assert.Equal("letter.pdf", instruction.FileName));
    }

    private static readonly Dictionary<string, string> QuotedPrintableSamples = new(StringComparer.Ordinal)
    {
        ["plain"] = "Plain text with a hard break\r\nand more\r\n",
        ["hex escapes"] = "caf=C3=A9 =3D sign=0D=0A",
        ["lowercase hex"] = "caf=c3=a9",
        ["soft breaks"] = "a line that wraps=\r\nhere and=\nhere",
        ["doubled equals"] = "a==41b",
        ["equals then text"] = "a=Zb",
        ["bad second digit"] = "a=4Zb",
        ["cr without lf"] = "a=\rb",
        ["ends on equals"] = "abc=",
        ["ends on one digit"] = "abc=4",
        ["ends in a soft break"] = "abc=\r"
    };

    public static TheoryData<string> QuotedPrintableSampleNames
    {
        get
        {
            var names = new TheoryData<string>();
            foreach (var name in QuotedPrintableSamples.Keys)
            {
                names.Add(name);
            }

            return names;
        }
    }

    /// <summary>
    /// The length the reader counts from quoted-printable bytes is the length
    /// MimeKit's decoder writes, for well-formed and malformed escapes alike.
    /// </summary>
    [Theory]
    [MemberData(nameof(QuotedPrintableSampleNames))]
    public void AQuotedPrintableLengthIsWhatMimeKitDecodes(string sample)
    {
        using var content = new MimeKit.MimeContent(
            new MemoryStream(Encoding.ASCII.GetBytes(QuotedPrintableSamples[sample])),
            MimeKit.ContentEncoding.QuotedPrintable);
        using var decoded = new MemoryStream();
        content.DecodeTo(decoded);

        Assert.Equal<long?>(decoded.Length, MimeKitPdfPigOpenXmlIntakeSourceReader.MeasuredDecodedLength(content));
    }

    /// <summary>
    /// A message whose video attachment is <paramref name="videoBytes"/> zero
    /// bytes in base64 wrapped at 76 characters, as mailers wrap it, or, when
    /// <paramref name="quotedPrintable"/>, that many "A" bytes in
    /// quoted-printable lines of 76 characters ending in soft line breaks,
    /// followed by an optional attachment. Written out directly, so the test
    /// never holds the video's bytes as well as the message's.
    /// </summary>
    private static TestEmail LargeVideoEmail(
        long videoBytes,
        (string FileName, string MediaType, byte[] Content)? after,
        bool quotedPrintable = false)
    {
        using var output = new MemoryStream();
        void Line(string text)
        {
            var bytes = Encoding.ASCII.GetBytes(text + "\r\n");
            output.Write(bytes, 0, bytes.Length);
        }

        Line("From: Synthetic sender <instructions@qdosassist.co.uk>");
        Line("To: Pegasus Intake <intake@example.test>");
        Line("Subject: QDOS test instruction");
        Line("MIME-Version: 1.0");
        Line("Content-Type: multipart/mixed; boundary=\"=_large\"");
        Line("");
        Line("--=_large");
        Line("Content-Type: text/plain; charset=utf-8");
        Line("");
        Line("The walkaround video is attached.");
        Line("--=_large");
        Line("Content-Type: video/mp4; name=\"walkaround.mp4\"");
        Line(quotedPrintable ? "Content-Transfer-Encoding: quoted-printable" : "Content-Transfer-Encoding: base64");
        Line("Content-Disposition: attachment; filename=walkaround.mp4");
        Line("");

        if (quotedPrintable)
        {
            // "A" stands for itself; 75 of them and the "=" of a soft line
            // break fill a line, and the last line carries the rest.
            const int bytesPerLine = 75;
            var softLine = Encoding.ASCII.GetBytes(new string('A', bytesPerLine) + "=\r\n");
            var left = videoBytes;
            while (left > bytesPerLine)
            {
                output.Write(softLine, 0, softLine.Length);
                left -= bytesPerLine;
            }

            Line(new string('A', (int)left));
        }
        else
        {
            // Three zero bytes encode to "AAAA"; 76 characters hold 19 groups, so
            // a full line is 57 bytes of video.
            var groups = videoBytes / 3;
            const int groupsPerLine = 19;
            var fullLine = Encoding.ASCII.GetBytes(new string('A', groupsPerLine * 4) + "\r\n");
            var remaining = groups;
            while (remaining > 0)
            {
                var count = (int)Math.Min(groupsPerLine, remaining);
                if (count == groupsPerLine)
                {
                    output.Write(fullLine, 0, fullLine.Length);
                }
                else
                {
                    Line(new string('A', count * 4));
                }

                remaining -= count;
            }
        }

        if (after is { } following)
        {
            Line("--=_large");
            Line($"Content-Type: {following.MediaType}; name=\"{following.FileName}\"");
            Line("Content-Transfer-Encoding: base64");
            Line($"Content-Disposition: attachment; filename={following.FileName}");
            Line("");
            var encoded = Convert.ToBase64String(following.Content);
            for (var offset = 0; offset < encoded.Length; offset += 76)
            {
                Line(encoded.Substring(offset, Math.Min(76, encoded.Length - offset)));
            }
        }

        Line("--=_large--");
        return new("large-video.eml", "message/rfc822", output.ToArray());
    }

    /// <summary>
    /// The root message's display view takes a part's length from the reader's
    /// record and never reads the part again: a video the reader has stopped
    /// decoding at the cap is not decoded again to measure it.
    /// </summary>
    [Fact]
    public void TheDisplayViewUsesARecordedLengthWithoutReadingThePartAgain()
    {
        var message = new MimeKit.MimeMessage();
        message.From.Add(MimeKit.MailboxAddress.Parse("sender@example.invalid"));
        message.To.Add(MimeKit.MailboxAddress.Parse("intake@example.test"));
        message.Subject = "Oversized video";
        var content = new CountingStream();
        var video = new MimeKit.MimePart("video", "mp4")
        {
            Content = new MimeKit.MimeContent(content),
            ContentDisposition = new MimeKit.ContentDisposition(MimeKit.ContentDisposition.Attachment),
            FileName = "walkaround.mp4"
        };
        content.ResetReads();
        message.Body = new MimeKit.Multipart("mixed") { new MimeKit.TextPart("plain") { Text = "Body" }, video };

        var display = LocalEmailDisplayReader.Read(
            message,
            new Dictionary<MimeKit.MimeEntity, long> { [video] = 100_000_002 });

        var attachment = Assert.Single(display.Attachments!);
        Assert.Equal("walkaround.mp4", attachment.FileName);
        Assert.Equal(100_000_002L, attachment.ContentLength);
        Assert.Equal(0, content.Reads);
    }

    private sealed class CountingStream() : MemoryStream(new byte[8192])
    {
        public int Reads { get; private set; }

        public void ResetReads() => Reads = 0;

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            Reads++;
            return base.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Reads++;
            return base.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static byte[] CreateArchive(params (string Name, byte[] Content)[] entries)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content, 0, content.Length);
            }
        }

        return output.ToArray();
    }

    /// <summary>A clock that stands still for a number of readings and shows one later time from then on.</summary>
    private sealed class ClockThatJumps(int readingsBefore, TimeSpan jump) : TimeProvider
    {
        private int readings;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ++readings <= readingsBefore ? 0 : jump.Ticks;
    }

    private static Task<IntakeSourceReadResult> ReadAsync(TestEmail source, TimeProvider? clock = null) =>
        new MimeKitPdfPigOpenXmlIntakeSourceReader(clock ?? TimeProvider.System).ReadAsync(
            new(
                source.FileName,
                source.MediaType,
                source.Content,
                Received,
                "staff:fixture",
                new IntakeSourceIdentity(IntakeSourceChannel.ManualUpload, Guid.NewGuid().ToString("N"))),
            CancellationToken.None);

    private const int PhotoWidth = 210;
    private const int PhotoHeight = 297;
    private const string FullPage = "612 0 0 792 0 0";
    private const string FallbackJpeg = "wrapped-jpeg";
    private const string FallbackPng = "long-samples";
    private const string FallbackJpx = "jpx";

    /// <summary>
    /// A raster PdfPig hands over as neither a JPEG nor a PNG: a JPEG behind
    /// <c>/FlateDecode</c>, which has no decoded samples, samples one row
    /// longer than the declared size, which PdfPig refuses as a PNG, or, for
    /// the paper-white page only, a JPEG 2000 codestream, which is drawn as
    /// its page.
    /// </summary>
    private static PdfFixtureImage FallbackOnlyImage(string fallback, byte[] rgb, string placement) => fallback switch
    {
        FallbackJpx when !rgb.AsSpan().ContainsAnyExcept((byte)0xff) => Jpeg2000Image(
            PhotoWidth,
            PhotoHeight,
            Convert.FromBase64String(Jpeg2000PaperWhiteCodestream),
            placement),
        FallbackJpeg => new(
            PhotoWidth,
            PhotoHeight,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter [/FlateDecode /DCTDecode]",
            Deflate(Jpeg(rgb)),
            placement),
        FallbackPng => new(
            PhotoWidth,
            PhotoHeight,
            "/ColorSpace /DeviceRGB /BitsPerComponent 8",
            [.. rgb, .. rgb[..(PhotoWidth * 3)]],
            placement),
        _ => throw new ArgumentOutOfRangeException(nameof(fallback))
    };

    /// <summary>A JPEG 2000 filter over bytes that are not JPEG 2000: nothing reads it.</summary>
    private static PdfFixtureImage UnreadableImage(string placement) => new(
        PhotoWidth,
        PhotoHeight,
        "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode",
        new byte[64],
        placement);

    private const int Jpeg2000PhotoWidth = 840;
    private const int Jpeg2000PhotoHeight = 1188;

    /// <summary>
    /// A JP2 file, written once with OpenJPEG 2.5.4 from a synthetic colour
    /// wave at 840 by 1188: small as JPEG 2000, and over the photograph
    /// threshold once drawn and kept as a JPEG.
    /// </summary>
    private const string Jpeg2000PhotographFile =
        "AAAADGpQICANCocKAAAAFGZ0eXBqcDIgAAAAAGpwMiAAAAAtanAyaAAAABZpaGRyAAAEpAAAA0gAAwcHAAAAAAAPY29scgEA"
        + "AAAAABAAAAN2anAyY/9P/1EALwAAAAADSAAABKQAAAAAAAAAAAAAA0gAAASkAAAAAAAAAAAAAwcBAQcBAQcBAf9SAAwAAAAB"
        + "AAUEBAAA/1wAI0J3IHbwdvB2wG8AbwBu4GdQZ1BnaFAFUAVQR1fTV9NXYv9kACUAAUNyZWF0ZWQgYnkgT3BlbkpQRUcgdmVy"
        + "c2lvbiAyLjUuNP+QAAoAAAAAAt8AAf+Tw5oQDB2eOYXDwtI9Ca9GGLLJ4Hl2C/8ilNyDml5DX3HTu8MawbogDCCxFXBTkPlU"
        + "b0f+hod9lfzUQUV84hGxbC5ES1j0c/w02PMNY821GdyFNfyrznC8RGJSArrFTIqhB7fuApRI+Qp8NjXD1GAUMm8iM1bZCfHp"
        + "rYvez7+Bd7xDKDlRsaMNdmibvj3UPlxl/sPbGg51MBzMkZcfSqlrMEEzMIvrX1Xo1pNY/bYmmKeylFblrjtJ4fd0wi9AfbDB"
        + "sY2yIeT3RKwSJijTw5v9SmQdfJ/YiC+dEly1NNQRKTFn9+sdFOPGL3Pgoy8ZLHAkjCoeCG6dxgIXDIhNcMYWbxbx0CC7XzjP"
        + "ngeT/M4VIDo2Y1JquJkpRnJWUQKsAc3ayt6eR6XgqSdiRmIL+UMt7aIkkN3DuU2qXtykw32IpNGSLcf+fjaBJSllrknAw9sa"
        + "DnUwHMyRlx9KqWswQTMwi+tfVejWk1j9tiaYp7KUVuWuO0nh93TCL0B9sMGxjbIh5PdErBImKNPDm/1KZB18n9iIL50SXLU0"
        + "1BEpMWf36x0U48Yvc+CjLxkscCSMKh4Ibp3GAhcMiE1wxhZvFvHQILtfOM+eB5P8zhUgOjZjUmq4mSlGclZRAqwBzdrK3p5H"
        + "peCpJ2JGYgv5Qy3toiSQ3cO5Tape3KTDfYik0ZItx/5+NoElKWWuScDD2xoOdTAczJGXH0qpazBBMzCL619V6NaTWP22Jpin"
        + "spRW5a47SeH3dMIvQH2wwbGNsiHk90SsEiYo08Ob/UpkHXyf2IgvnRJctTTUESkxZ/frHRTjxi9z4KMvGSxwJIwqHghuncYC"
        + "FwyITXDGFm8W8dAgu184z54Hk/zOFSA6NmNSariZKUZyVlECrAHN2srenkel4KknYkZiC/lDLe2iJJDdw7lNql7cpMN9iKTR"
        + "ki3H/n42gSUpZa5JwICAgICAgICAgICAgP/Z";

    /// <summary>A bare JPEG 2000 codestream, written the same way, of a 210 by 297 paper-white page.</summary>
    private const string Jpeg2000PaperWhiteCodestream =
        "/0//UQAvAAAAAADSAAABKQAAAAAAAAAAAAAA0gAAASkAAAAAAAAAAAADBwEBBwEBBwEB/1IADAAAAAEABQQEAAH/XAATQEBI"
        + "SFBISFBISFBISFBISFD/ZAAlAAFDcmVhdGVkIGJ5IE9wZW5KUEVHIHZlcnNpb24gMi41LjT/kAAKAAAAAAA1AAH/k8+0FBQA"
        + "XKcqz7QUFABcpyrPtBQUAFynKoCAgICAgICAgICAgICAgP/Z";

    private static PdfFixtureImage Jpeg2000Photograph(string placement) => Jpeg2000Image(
        Jpeg2000PhotoWidth,
        Jpeg2000PhotoHeight,
        Convert.FromBase64String(Jpeg2000PhotographFile),
        placement);

    private static PdfFixtureImage Jpeg2000Image(int width, int height, byte[] stream, string placement) => new(
        width,
        height,
        "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /JPXDecode",
        stream,
        placement);

    /// <summary>
    /// An embedded JBIG2 stream that is only a black 210 by 297 page: a page
    /// information segment (default pixel black), then end of page.
    /// </summary>
    private static readonly byte[] Jbig2BlackPage =
    [
        0, 0, 0, 0, 48, 0, 1, 0, 0, 0, 19,
        0, 0, 0, 210, 0, 0, 1, 41, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0,
        0, 0, 0, 1, 49, 0, 1, 0, 0, 0, 0
    ];

    private static byte[] PhotographPixels(int seed)
    {
        var pixels = new byte[PhotoWidth * PhotoHeight * 3];
        new Random(seed).NextBytes(pixels);
        return pixels;
    }

    private static byte[] PaperWhitePixels() => Enumerable.Repeat((byte)0xff, PhotoWidth * PhotoHeight * 3).ToArray();

    private static byte[] Jpeg(byte[] rgb, int quality = 90)
    {
        using var bitmap = new SKBitmap(PhotoWidth, PhotoHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var pixel = 0; pixel < PhotoWidth * PhotoHeight; pixel++)
        {
            bitmap.SetPixel(
                pixel % PhotoWidth,
                pixel / PhotoWidth,
                new SKColor(rgb[pixel * 3], rgb[(pixel * 3) + 1], rgb[(pixel * 3) + 2]));
        }

        using var jpeg = bitmap.Encode(SKEncodedImageFormat.Jpeg, quality);
        return jpeg.ToArray();
    }

    private static byte[] Deflate(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
        {
            zlib.Write(bytes);
        }

        return output.ToArray();
    }

    /// <summary>
    /// Two text pages, each placing one image: page one an image declared at
    /// 10,001 by 10,000 samples (never decoded), page two an ordinary 2 by 2
    /// image that would otherwise be extracted.
    /// </summary>
    private static byte[] BuildTwoPagePdfOverThePixelBudget(string firstPageText, string secondPageText) =>
        BuildPdf(
            new(firstPageText, RawRgbImage(10_001, 10_000, [0xff, 0xff, 0xff])),
            new(secondPageText, RawRgbImage(2, 2, [.. Enumerable.Range(0, 12).Select(value => (byte)(value * 20))])));

    private static PdfFixtureImage RawRgbImage(int width, int height, byte[] pixels) =>
        new(width, height, "/ColorSpace /DeviceRGB /BitsPerComponent 8", pixels, "100 0 0 100 20 20");

    /// <summary>
    /// A letter-size PDF from object bodies: each page places its images
    /// (declared size, the rest of the image dictionary, the encoded stream)
    /// and, when it has any, one line of text.
    /// </summary>
    private static byte[] BuildPdf(params PdfFixturePage[] pages)
    {
        var fontObject = pages.Length + 3;
        var objectBodies = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes(
                $"<< /Type /Pages /Kids [{string.Join(' ', pages.Select((_, index) => $"{index + 3} 0 R"))}] "
                + $"/Count {pages.Length} >>")
        };
        var pageObjects = new List<byte[]>();
        foreach (var page in pages)
        {
            var firstImageObject = fontObject + 1 + pageObjects.Count;
            var contentObject = firstImageObject + page.Images.Length;
            var images = string.Join(
                ' ',
                page.Images.Select((_, index) => $"/Im{index + 1} {firstImageObject + index} 0 R"));
            objectBodies.Add(Encoding.ASCII.GetBytes(
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
                + $"/Resources << /XObject << {images} >> /Font << /F1 {fontObject} 0 R >> >> "
                + $"/Contents {contentObject} 0 R >>"));
            pageObjects.AddRange(page.Images.Select(ImageObject));
            pageObjects.Add(ContentObject(page));
        }

        objectBodies.Add(Encoding.ASCII.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        objectBodies.AddRange(pageObjects);

        using var output = new MemoryStream();
        output.Write(Encoding.ASCII.GetBytes("%PDF-1.4\n"));
        var offsets = new List<long>();
        for (var index = 0; index < objectBodies.Count; index++)
        {
            offsets.Add(output.Position);
            output.Write(Encoding.ASCII.GetBytes($"{index + 1} 0 obj\n"));
            output.Write(objectBodies[index]);
            output.Write(Encoding.ASCII.GetBytes("\nendobj\n"));
        }

        var xref = output.Position;
        output.Write(Encoding.ASCII.GetBytes($"xref\n0 {objectBodies.Count + 1}\n0000000000 65535 f \n"));
        foreach (var offset in offsets)
        {
            output.Write(Encoding.ASCII.GetBytes($"{offset:0000000000} 00000 n \n"));
        }

        output.Write(Encoding.ASCII.GetBytes(
            $"trailer\n<< /Size {objectBodies.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        return output.ToArray();

        static byte[] ImageObject(PdfFixtureImage image) =>
        [
            .. Encoding.ASCII.GetBytes(
                $"<< /Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} "
                + $"{image.Dictionary} /Length {image.Stream.Length} >>\nstream\n"),
            .. image.Stream,
            .. Encoding.ASCII.GetBytes("\nendstream")
        ];

        static byte[] ContentObject(PdfFixturePage page)
        {
            var operators = Encoding.ASCII.GetBytes(
                string.Concat(page.Images.Select((image, index) => $"q\n{image.Placement} cm\n/Im{index + 1} Do\nQ\n"))
                + (page.Text is null ? string.Empty : $"BT /F1 12 Tf 72 720 Td ({page.Text}) Tj ET"));
            return
            [
                .. Encoding.ASCII.GetBytes($"<< /Length {operators.Length} >>\nstream\n"),
                .. operators,
                .. Encoding.ASCII.GetBytes("\nendstream")
            ];
        }
    }

    /// <param name="Text">One line of text, or none for a page that is only its images.</param>
    private sealed record PdfFixturePage(string? Text, params PdfFixtureImage[] Images);

    /// <param name="Dictionary">The image dictionary beyond its type, size and length.</param>
    /// <param name="Placement">The matrix that places the image on the page.</param>
    private sealed record PdfFixtureImage(int Width, int Height, string Dictionary, byte[] Stream, string Placement);

    private static byte[] BuildLabelledTableDocx() => BuildDocx(
        BuildTable(["Claim Number", "Registration"], ["CLM-9003", "AB12 CDE"]));

    private static byte[] BuildTwoTableDocx() => BuildDocx(
        BuildTable(["First table"]),
        BuildTable(["Second table"]));

    private static byte[] BuildDocx(params Table[] tables)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(
            stream,
            WordprocessingDocumentType.Document,
            autoSave: true))
        {
            var body = new Body();
            body.AppendChild(new Paragraph(new Run(new Text("Assessment instruction"))));
            foreach (var table in tables)
            {
                body.AppendChild(table);
            }

            body.AppendChild(new Paragraph(new Run(new Text("End of instruction"))));
            document.AddMainDocumentPart().Document = new Document(body);
        }

        return stream.ToArray();
    }

    private static Table BuildTable(params string[][] rows)
    {
        var table = new Table();
        foreach (var row in rows)
        {
            var tableRow = new TableRow();
            foreach (var cell in row)
            {
                tableRow.AppendChild(new TableCell(new Paragraph(new Run(new Text(cell)))));
            }

            table.AppendChild(tableRow);
        }

        return table;
    }
}
