using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The Mileage source list names a figure by its document's file name
/// (operator, 7 December 2026), read from the label the intake reader gave the
/// fragment the figure was read from.
/// </summary>
public sealed class IntakeSourceLabelsTests
{
    [Theory]
    [InlineData("upload-page", IntakeEvidenceSource.PdfContent, "uploaded Instruction.pdf, page 2", "Instruction.pdf")]
    [InlineData("upload-whole", IntakeEvidenceSource.DocumentContent, "uploaded Report.docx", "Report.docx")]
    [InlineData("attachment-page", IntakeEvidenceSource.PdfContent,
        "Instruction from QDOS, attachment 1: Instruction.pdf, page 1", "Instruction.pdf")]
    [InlineData("attachment-table", IntakeEvidenceSource.DocumentContent,
        "Instruction from QDOS, attachment 2: Details.docx, table 1 row 3 column 2", "Details.docx")]
    [InlineData("attachment-form", IntakeEvidenceSource.PdfContent,
        "Mail, attachment 1: Form.pdf, form field Mileage", "Form.pdf")]
    [InlineData("nested-attachment", IntakeEvidenceSource.ImageContent,
        "Mail, attachment 1: Forwarded.msg, attachment 2: Odometer.jpg", "Odometer.jpg")]
    [InlineData("embedded-image", IntakeEvidenceSource.ImageContent,
        "uploaded Pack.pdf, embedded image 3", "Pack.pdf")]
    [InlineData("comma-in-name", IntakeEvidenceSource.PdfContent,
        "uploaded Smith, J instruction.pdf, page 1", "Smith, J instruction.pdf")]
    public void TheFileIsReadFromTheLabel(
        string scenario, IntakeEvidenceSource source, string label, string expected)
    {
        _ = scenario;
        Assert.Equal(expected, IntakeSourceLabels.FileName(source, label));
    }

    [Theory]
    [InlineData("body", IntakeEvidenceSource.EmailBody, "uploaded Mail.eml, message body")]
    [InlineData("subject", IntakeEvidenceSource.Subject, "uploaded Mail.eml")]
    [InlineData("staff", IntakeEvidenceSource.StaffCorrection, "uploaded Instruction.pdf")]
    [InlineData("principal", IntakeEvidenceSource.PrincipalDeclaration, "Principal API")]
    [InlineData("bare-label", IntakeEvidenceSource.PdfContent, "instruction.pdf")]
    [InlineData("blank", IntakeEvidenceSource.PdfContent, " ")]
    public void AReadingFromNoFileHasNoFileName(string scenario, IntakeEvidenceSource source, string label)
    {
        _ = scenario;
        Assert.Null(IntakeSourceLabels.FileName(source, label));
    }
}
