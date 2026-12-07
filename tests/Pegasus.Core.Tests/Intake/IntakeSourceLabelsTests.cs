using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The Mileage source list names a figure by its document's file name
/// (operator, 7 December 2026): the receipt asset whose label the reading's
/// label begins with, so a name is never cut at a comma it contains.
/// </summary>
public sealed class IntakeSourceLabelsTests
{
    private static readonly IntakeAssetRecord Source = Asset("uploaded source", "Report, page 2.pdf", IntakeAssetKind.Source);
    private static readonly IntakeAssetRecord MailSource = Asset("uploaded source", "mail.eml", IntakeAssetKind.Source);
    private static readonly IntakeAssetRecord Instruction = Asset("uploaded mail.eml, attachment 1: Instruction.pdf");
    private static readonly IntakeAssetRecord Forwarded = Asset("uploaded mail.eml, attachment 2: Forwarded.msg");
    private static readonly IntakeAssetRecord Nested = Asset("uploaded mail.eml, attachment 2: Forwarded.msg, attachment 3: Odometer.jpg");
    private static readonly IntakeAssetRecord Delimited = Asset(
        "uploaded mail.eml, attachment 4: Notes, attachment 1: draft.pdf", "Notes, attachment 1: draft.pdf");
    private static readonly IntakeAssetRecord SameName = Asset("uploaded mail.eml, attachment 5: Instruction.pdf");
    private static readonly IntakeAssetRecord Embedded = Asset(
        "uploaded mail.eml, attachment 1: Instruction.pdf, page 2, image 1", IntakeAssetKind.EmbeddedImage);

    private static readonly IReadOnlyList<IntakeAssetRecord> MailAssets =
        [MailSource, Instruction, Forwarded, Nested, Delimited, SameName, Embedded];

    [Theory]
    [InlineData("attachment-page", "uploaded mail.eml, attachment 1: Instruction.pdf, page 1", "Instruction.pdf")]
    [InlineData("attachment-table", "uploaded mail.eml, attachment 1: Instruction.pdf, table 1 row 3 column 2", "Instruction.pdf")]
    [InlineData("attachment-form", "uploaded mail.eml, attachment 1: Instruction.pdf, form field Mileage", "Instruction.pdf")]
    [InlineData("embedded-image", "uploaded mail.eml, attachment 1: Instruction.pdf, page 2, image 1", "Instruction.pdf")]
    [InlineData("nested", "uploaded mail.eml, attachment 2: Forwarded.msg, attachment 3: Odometer.jpg", "Odometer.jpg")]
    [InlineData("attachment-in-name", "uploaded mail.eml, attachment 4: Notes, attachment 1: draft.pdf, page 1", "Notes, attachment 1: draft.pdf")]
    public void TheFileIsTheAssetTheReadingWasReadFrom(string scenario, string label, string expected)
    {
        _ = scenario;
        Assert.Equal(expected, IntakeSourceLabels.FileName(MailAssets, IntakeEvidenceSource.PdfContent, label));
    }

    [Fact]
    public void AnUploadedFileWhoseNameHoldsADelimiterIsNamedWhole()
    {
        Assert.Equal(
            "Report, page 2.pdf",
            IntakeSourceLabels.FileName([Source], IntakeEvidenceSource.PdfContent, "uploaded Report, page 2.pdf, page 1"));
        Assert.Equal(
            "Report, page 2.pdf",
            IntakeSourceLabels.FileName([Source], IntakeEvidenceSource.DocumentContent, "uploaded Report, page 2.pdf"));
    }

    [Fact]
    public void TwoAttachmentsOfOneNameAreTwoDocuments()
    {
        var first = IntakeSourceLabels.DocumentOf(
            MailAssets, IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 1: Instruction.pdf, page 1");
        var second = IntakeSourceLabels.DocumentOf(
            MailAssets, IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 5: Instruction.pdf, page 1");

        Assert.Equal(Instruction.Id, first?.Id);
        Assert.Equal(SameName.Id, second?.Id);
    }

    [Theory]
    [InlineData("body", IntakeEvidenceSource.EmailBody, "uploaded mail.eml, message body")]
    [InlineData("subject", IntakeEvidenceSource.Subject, "uploaded mail.eml")]
    [InlineData("staff", IntakeEvidenceSource.StaffCorrection, "uploaded mail.eml, attachment 1: Instruction.pdf")]
    [InlineData("principal", IntakeEvidenceSource.PrincipalDeclaration, "Principal API")]
    [InlineData("no-asset", IntakeEvidenceSource.PdfContent, "uploaded other.eml, attachment 1: Instruction.pdf")]
    [InlineData("prefix-only", IntakeEvidenceSource.PdfContent, "uploaded mail.eml, attachment 1: Instruction.pdfx")]
    [InlineData("blank", IntakeEvidenceSource.PdfContent, " ")]
    public void AReadingFromNoAssetHasNoFileName(string scenario, IntakeEvidenceSource source, string label)
    {
        _ = scenario;
        Assert.Null(IntakeSourceLabels.FileName([Instruction], source, label));
    }

    private static IntakeAssetRecord Asset(string label, IntakeAssetKind kind = IntakeAssetKind.Attachment) =>
        Asset(label, label[(label.LastIndexOf(": ", StringComparison.Ordinal) + 2)..], kind);

    private static IntakeAssetRecord Asset(string label, string fileName, IntakeAssetKind kind = IntakeAssetKind.Attachment) =>
        new(Guid.NewGuid(), label, fileName, "application/pdf", kind, IntakeAssetDisposition.Attachment, 1, "hash",
            "key", null, null, null, null);
}
