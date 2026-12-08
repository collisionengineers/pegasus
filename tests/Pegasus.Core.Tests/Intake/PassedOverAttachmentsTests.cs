using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The lines that name a file the reader passed over are the operator's own,
/// and a receipt's passed-over files are read off its evidence in order.
/// </summary>
public sealed class PassedOverAttachmentsTests
{
    [Fact]
    public void TheLinesAreTheOnesTheOperatorGave()
    {
        Assert.Equal("notes.vcf was not kept: this file type is not read.", PassedOverAttachments.FileTypeNotRead("notes.vcf"));
        Assert.Equal(
            "walkaround.mp4 was not kept: it is larger than the video Pegasus keeps.",
            PassedOverAttachments.VideoOverCap("walkaround.mp4"));
        Assert.Equal(
            "photos.zip could not be opened: it may be password-protected or damaged; its files are not on the Case.",
            PassedOverAttachments.ArchiveUnreadable("photos.zip"));
        Assert.Equal(
            "photos.zip was not opened: it holds more files, or expands larger, than Pegasus opens.",
            PassedOverAttachments.ArchiveOverBound("photos.zip"));
        Assert.Equal(
            "photos.zip/inner.zip was not opened: it is an archive inside an archive.",
            PassedOverAttachments.NestedArchive("photos.zip/inner.zip"));
        Assert.Equal(
            "photos.rar was kept but not opened: Pegasus does not open this kind of archive.",
            PassedOverAttachments.ArchiveKindNotOpened("photos.rar"));
    }

    [Fact]
    public void LinesReadsThePassedOverFilesOffTheEvidenceInReadingOrder()
    {
        IntakeEvidence[] evidence =
        [
            new(IntakeEvidenceSource.PdfContent, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.Information, "pdf-engine", "read"),
            new(IntakeEvidenceSource.FileName, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.Information, IntakeEvidenceSignals.AttachmentNotKept, "first.vcf was not kept: this file type is not read."),
            new(IntakeEvidenceSource.SystemDefault, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.Information, IntakeEvidenceSignals.RecognizedNonImageDocument, "document"),
            new(IntakeEvidenceSource.FileName, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.Information, IntakeEvidenceSignals.AttachmentNotKept, "clip.mp4 was not kept: it is larger than the video Pegasus keeps.")
        ];

        Assert.Collection(
            PassedOverAttachments.Lines(evidence),
            line => Assert.Equal("first.vcf was not kept: this file type is not read.", line),
            line => Assert.Equal("clip.mp4 was not kept: it is larger than the video Pegasus keeps.", line));
        Assert.Empty(PassedOverAttachments.Lines(Array.Empty<IntakeEvidence>()));
    }
}
