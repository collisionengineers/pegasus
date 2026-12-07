using System.Globalization;
using System.Text;
using MimeKit;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

/// <summary>
/// An MP4 or MOV attached to an e-mail is kept as an intake asset, as a PDF or a
/// Word document is, so the Case files it with the video preview (issue 2433:
/// four videos on QDOS26222-p were dropped by the reader).
/// </summary>
public sealed class EmailVideoAttachmentReaderTests
{
    private static readonly byte[] FirstVideo = [0, 0, 0, 24, .. "ftypmp42"u8, 1, 2, 3, 4];
    private static readonly string[] ThreeVideos = ["2_videowamid-V1.mp4", "3_videowamid-V1.mov", "videowamid-V1.mp4"];
    private static readonly byte[] SecondVideo = [0, 0, 0, 20, .. "ftypqt  "u8, 9, 8, 7, 6];

    [Theory]
    [InlineData("clip.mp4", "video/mp4", "video/mp4")]
    [InlineData("clip.mov", "video/quicktime", "video/quicktime")]
    [InlineData("clip.mp4", "application/octet-stream", "video/mp4")]
    [InlineData("clip.MOV", "application/octet-stream", "video/quicktime")]
    public async Task AnEmailedVideoIsKeptAsAnAttachmentWithTheTypeThePreviewKnows(
        string fileName, string declaredType, string keptType)
    {
        var read = await ReadAsync(Message((fileName, declaredType, FirstVideo)));

        var video = Assert.Single(read.AssetCandidates, asset => asset.FileName == fileName);
        Assert.Equal(keptType, video.MediaType);
        Assert.Equal(IntakeAssetKind.Attachment, video.Kind);
        Assert.Equal(IntakeAssetDisposition.Attachment, video.Disposition);
        Assert.Equal(FirstVideo, video.Content.ToArray());
        Assert.Contains(read.AttachmentRecords, descriptor =>
            descriptor.FileName == fileName && descriptor.SourceLabel is not null);
        Assert.DoesNotContain(read.Issues, issue => issue.Code == "video-review-required");
    }

    [Fact]
    public async Task EveryVideoOfAnEmailIsKeptNotOnlyTheFirst()
    {
        var read = await ReadAsync(Message(
            ("videowamid-V1.mp4", "video/mp4", FirstVideo),
            ("2_videowamid-V1.mp4", "video/mp4", SecondVideo),
            ("3_videowamid-V1.mov", "video/quicktime", FirstVideo)));

        Assert.Equal(
            ThreeVideos,
            read.AssetCandidates.Where(asset => asset.Kind == IntakeAssetKind.Attachment)
                .Select(asset => asset.FileName).Order(StringComparer.Ordinal).ToArray());
        Assert.False(read.IsIncomplete);
    }

    /// <summary>
    /// Keeping a video never costs another attachment: a 24 MiB video and a
    /// 2 MiB picture together pass the 25 MiB decoded budget of the other
    /// parts, and both are kept whichever comes first, with the read complete.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALargeVideoDoesNotUseTheBudgetOfTheOtherAttachments(bool videoFirst)
    {
        var video = new byte[24 * 1024 * 1024];
        FirstVideo.CopyTo(video, 0);
        var picture = new byte[2 * 1024 * 1024];
        picture[0] = 0xFF;
        picture[1] = 0xD8;
        picture[2] = 0xFF;
        (string, string, byte[]) clip = ("long-clip.mp4", "video/mp4", video);
        (string, string, byte[]) photo = ("vehicle.jpg", "image/jpeg", picture);

        List<(string, string, byte[])> parts = videoFirst ? [clip, photo] : [photo, clip];
        var read = await ReadAsync(Message([.. parts]));

        Assert.False(read.IsIncomplete);
        Assert.DoesNotContain(read.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Contains(read.AssetCandidates, asset => asset.FileName == "long-clip.mp4" && asset.Content.Length == video.Length);
        Assert.Contains(read.AssetCandidates, asset => asset.FileName == "vehicle.jpg" && asset.Content.Length == picture.Length);
    }

    /// <summary>
    /// A video over its limit is refused while it is decoded and not kept; the
    /// note is recorded and the rest of the message reads complete, whichever
    /// comes first.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOversizedVideoIsNotKeptAndTheRestOfTheMessageReadsComplete(bool videoFirst)
    {
        var video = new byte[2 * 1024 * 1024];
        FirstVideo.CopyTo(video, 0);
        var picture = new byte[64 * 1024];
        picture[0] = 0xFF;
        picture[1] = 0xD8;
        picture[2] = 0xFF;
        (string, string, byte[]) clip = ("long-clip.mp4", "video/mp4", video);
        (string, string, byte[]) photo = ("vehicle.jpg", "image/jpeg", picture);

        List<(string, string, byte[])> parts = videoFirst ? [clip, photo] : [photo, clip];
        var read = await ReadAsync(Message([.. parts]), maximumVideoBytes: 1024 * 1024);

        Assert.False(read.IsIncomplete);
        var note = Assert.Single(read.Issues, issue => issue.Code == "video-too-large");
        Assert.Contains("long-clip.mp4", note.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(read.AssetCandidates, asset => asset.FileName == "long-clip.mp4");
        Assert.Contains(read.AssetCandidates, asset => asset.FileName == "vehicle.jpg" && asset.Content.Length == picture.Length);
    }

    /// <summary>
    /// A PDF either side of the boundary a 24 MiB video would have crossed
    /// (24 MiB + 0.5 MiB is under 25 MiB, 24 MiB + 2 MiB is over) is kept and
    /// read with the video in either order.
    /// </summary>
    [Theory]
    [InlineData(true, 512 * 1024)]
    [InlineData(false, 512 * 1024)]
    [InlineData(true, 2 * 1024 * 1024)]
    [InlineData(false, 2 * 1024 * 1024)]
    public async Task AVideoNeverCostsAPdfEitherSideOfTheBudget(bool videoFirst, int pdfPadding)
    {
        var video = new byte[24 * 1024 * 1024];
        FirstVideo.CopyTo(video, 0);
        var pdf = PaddedPdf(pdfPadding);
        (string, string, byte[]) clip = ("long-clip.mp4", "video/mp4", video);
        (string, string, byte[]) letter = ("letter.pdf", "application/pdf", pdf);

        List<(string, string, byte[])> parts = videoFirst ? [clip, letter] : [letter, clip];
        var read = await ReadAsync(Message([.. parts]));

        Assert.DoesNotContain(read.Issues, issue => issue.Code == "intake_limit_exceeded");
        Assert.Contains(read.AssetCandidates, asset => asset.FileName == "long-clip.mp4" && asset.Content.Length == video.Length);
        Assert.Contains(read.AssetCandidates, asset => asset.FileName == "letter.pdf" && asset.Content.Length == pdf.Length);
    }

    /// <summary>
    /// A small e-mail attached to the e-mail is opened, and a small video in it
    /// is kept like one attached directly. (An attached message is charged to
    /// the shared budget before it is opened, as on dev, so a large video in
    /// one can still stop it being opened.)
    /// </summary>
    [Fact]
    public async Task ASmallVideoInASmallAttachedEmailIsKept()
    {
        var inner = Message(("forwarded-clip.mp4", "video/mp4", FirstVideo));
        var outer = new MimeMessage();
        outer.From.Add(new MailboxAddress("Synthetic Sender", "synthetic@example.test"));
        outer.To.Add(new MailboxAddress("Synthetic Intake", "intake@example.test"));
        outer.Subject = "FW RTA";
        outer.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Forwarded." },
            new MessagePart("rfc822", inner)
            {
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = "forwarded.eml" }
            }
        };

        var read = await ReadAsync(outer);

        var video = Assert.Single(read.AssetCandidates, asset => asset.FileName == "forwarded-clip.mp4");
        Assert.Equal("video/mp4", video.MediaType);
        Assert.Equal(FirstVideo, video.Content.ToArray());
        Assert.False(read.IsIncomplete);
    }

    private static byte[] PaddedPdf(int padding)
    {
        var text = new StringBuilder("%PDF-1.4\n");
        List<int> offsets = [];
        void Add(string body)
        {
            offsets.Add(text.Length);
            text.Append(body);
        }

        Add("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Add("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Add("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>\nendobj\n");
        Add("4 0 obj\n<< /Length " + padding.ToString(CultureInfo.InvariantCulture) + " >>\nstream\n"
            + new string(' ', padding) + "\nendstream\nendobj\n");
        var xref = text.Length;
        text.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            text.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        text.Append("trailer\n<< /Size 5 /Root 1 0 R >>\nstartxref\n")
            .Append(xref.ToString(CultureInfo.InvariantCulture))
            .Append("\n%%EOF\n");
        return Encoding.Latin1.GetBytes(text.ToString());
    }

    private static Task<IntakeSourceReadResult> ReadAsync(MimeMessage message, long? maximumVideoBytes = null)
    {
        using var output = new MemoryStream();
        message.WriteTo(output);
        var reader = maximumVideoBytes is { } limit
            ? new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System) { MaximumVideoBytes = limit }
            : new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        return reader.ReadAsync(
            new(
                "instruction.eml",
                "message/rfc822",
                output.ToArray(),
                DateTimeOffset.UtcNow,
                "reference-evidence",
                new(IntakeSourceChannel.ManualUpload, "email-video-attachments")),
            CancellationToken.None);
    }

    private static MimeMessage Message(params (string FileName, string MediaType, byte[] Bytes)[] attachments)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Synthetic Sender", "synthetic@example.test"));
        message.To.Add(new MailboxAddress("Synthetic Intake", "intake@example.test"));
        message.Subject = "FW RTA";
        var multipart = new Multipart("mixed") { new TextPart("plain") { Text = "Please see the attached." } };
        foreach (var attachment in attachments)
        {
            var typeParts = attachment.MediaType.Split('/', 2);
            multipart.Add(new MimePart(typeParts[0], typeParts[1])
            {
                FileName = attachment.FileName,
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                ContentTransferEncoding = ContentEncoding.Base64,
                Content = new MimeContent(new MemoryStream(attachment.Bytes, writable: false))
            });
        }

        message.Body = multipart;
        return message;
    }
}
