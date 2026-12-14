using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake.Pch;

/// <summary>
/// Every PCH instruction starts with an Inspection. Recognition of an
/// accompanying report belongs to filing, independent of this classification.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class PchMailClassificationTests
{
    private const string InstructionLabel = "pch.eml, attachment Engineer Inspection Request.DOC";

    private const string AuditRequest =
        "URGENT NEW INSTRUCTION (Connexus Audit Report)\n"
        + "Vehicle Make: BMW X6\n"
        + "Registration No: F11RWC\n"
        + "Audit Report needed - please find original engineers report\n"
        + "Arrange inspection within 24 hours and provide full report within 48 hours";

    [Fact]
    public void TheTotalClaimsInspectionRequestIsAnInspection()
    {
        var read = Read(PchInstructionExtractionPolicyTests.TotalClaimsInstruction);
        var selection = Select(read);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);

        var result = Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.NewInstruction, result.Category);
        Assert.Equal(CaseType.Inspection, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Fact]
    public void ACreditRepairInspectionRequestIsAnInspection()
    {
        var read = Read("CREDIT REPAIR\nInspection Request\nRegistration No: AB12CDE");

        var result = Classify(read, read.Content);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(CaseType.Inspection, result.CaseType);
    }

    [Fact]
    public void AConnexusAuditRequestWithNoOriginalReportIsAnInspection()
    {
        var read = Read(AuditRequest);

        var result = Classify(read, read.Content);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(CaseType.Inspection, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Theory]
    [InlineData("Total Loss Report")]
    [InlineData("Montgomery Assessors\nConsulting Motor Engineers\nDate of Inspection: 01/12/2026\nRepairable")]
    public void AConnexusAuditRequestWithItsOriginalReportIsAnInspection(string report)
    {
        var instruction = Read(AuditRequest);
        var read = instruction with
        {
            Content =
            [
                .. instruction.Content,
                new(IntakeEvidenceSource.PdfContent, "pch.eml, attachment Report.pdf", report)
            ]
        };

        var result = Classify(read, instruction.Content);

        Assert.Equal(CaseType.Inspection, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    /// <summary>
    /// The outcome a filed file states by itself is read as an Audit
    /// attachment's is, and the Audit's own notification states none.
    /// </summary>
    [Fact]
    public void AFiledFileStatesItsOutcomeAsAnAttachmentDoes()
    {
        Assert.Equal(
            AuditAssessment.TotalLoss,
            PrincipalMailClassificationPolicy.FileStatedOutcome(
                [new(IntakeEvidenceSource.PdfContent, "report.pdf, page 1", "Total Loss Report")]));
        Assert.Null(PrincipalMailClassificationPolicy.FileStatedOutcome(
            [new(IntakeEvidenceSource.PdfContent, "photos.pdf, page 1", "IMG_0001.jpg")]));
        Assert.Null(PrincipalMailClassificationPolicy.FileStatedOutcome(
            [new(IntakeEvidenceSource.PdfContent, "notice.pdf, page 1", "AUDIT REPORT NOTIFICATION\nRepairable")]));
    }

    /// <summary>
    /// PCH's Connexus Audit Report request is the instruction, whatever it
    /// says of the report it awaits: it never states the original's outcome.
    /// </summary>
    [Fact]
    public void ThePchAuditRequestStatesNoOutcomeOfItsOwn()
    {
        Assert.Null(PrincipalMailClassificationPolicy.FileStatedOutcome(
            [new(IntakeEvidenceSource.DocumentContent, InstructionLabel, AuditRequest + "\nWe await the Total Loss Report")]));
    }

    [Fact]
    public void ATitleMentionedInASentenceDoesNotSelectTheTotalClaimsForm()
    {
        var read = Read(
            "Please do not inspect; the old form was headed URGENT NEW INSTRUCTION (Total Claims Solutions)\n"
            + "Vehicle Make: BMW X6\n"
            + "Registration No: F11RWC");

        Assert.Equal(InstructionPolicySelectionOutcome.NotApplicable, Select(read).Outcome);
    }

    [Fact]
    public void AnAuditFormsOwnInspectionWordingDoesNotCompeteWithIt()
    {
        var read = Read(AuditRequest);

        var result = Classify(read, Select(read).InstructionContent);

        Assert.Equal(CaseType.Inspection, result.CaseType);
    }

    [Fact]
    public void ASeparateInspectionRequestBesideAnAuditRequestSelectsNoType()
    {
        var audit = Read(AuditRequest);
        var read = audit with
        {
            Content =
            [
                .. audit.Content,
                new(
                    IntakeEvidenceSource.DocumentContent,
                    "pch.eml, attachment Second Inspection Request.DOC",
                    PchInstructionExtractionPolicyTests.TotalClaimsInstruction)
            ]
        };
        var selection = Select(read);
        Assert.Equal(2, selection.InstructionContent.Count);

        var result = Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Unclassified, result.Outcome);
        Assert.Null(result.CaseType);
    }

    private static InstructionPolicySelection Select(IntakeSourceReadResult read) =>
        new InstructionExtractionPolicySelector([new PchInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);

    private static MailClassificationResult Classify(
        IntakeSourceReadResult read, IReadOnlyList<IntakeContentFragment> instructionContent) =>
        new PrincipalMailClassificationPolicy(PchInstructionExtractionPolicy.SupportedPrincipalCode)
            .Classify(read, instructionContent);

    private static IntakeSourceReadResult Read(string instructionText) =>
        new(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.DocumentContent, InstructionLabel, instructionText)],
            [
                new(IntakeEvidenceSource.Sender, "claims@pch-ltd.com"),
                new(IntakeEvidenceSource.Subject, "New instruction")
            ],
            [],
            RequiresOcr: false);
}
