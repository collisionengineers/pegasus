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
    private static readonly byte[] Letter = [37, 80, 68, 70];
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
        var read = await ReadAsync(Message(("note.pdf", "application/pdf", Letter), (fileName, declaredType, FirstVideo)));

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

    private static Task<IntakeSourceReadResult> ReadAsync(MimeMessage message)
    {
        using var output = new MemoryStream();
        message.WriteTo(output);
        return new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System).ReadAsync(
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
