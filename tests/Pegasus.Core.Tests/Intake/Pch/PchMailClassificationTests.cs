using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake.Pch;

/// <summary>
/// The Case type of a PCH instruction: every inspection request is Inspection +
/// Audit, and a Connexus Audit Report request is a standalone Audit, with the
/// original report or without it (docs/product/principals.md, Work type).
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
    public void TheTotalClaimsInspectionRequestIsAnInspectionAndAudit()
    {
        var read = Read(PchInstructionExtractionPolicyTests.TotalClaimsInstruction);
        var selection = Select(read);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);

        var result = Classify(read, selection.InstructionContent);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(MailCategory.NewInstruction, result.Category);
        Assert.Equal(CaseType.InspectionAndAudit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Fact]
    public void ACreditRepairInspectionRequestIsAnInspectionAndAudit()
    {
        var read = Read("CREDIT REPAIR\nInspection Request\nRegistration No: AB12CDE");

        var result = Classify(read, read.Content);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(CaseType.InspectionAndAudit, result.CaseType);
    }

    [Fact]
    public void AConnexusAuditRequestWithNoOriginalReportIsAStandaloneAudit()
    {
        var read = Read(AuditRequest);

        var result = Classify(read, read.Content);

        Assert.Equal(MailClassificationOutcome.Classified, result.Outcome);
        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    [Fact]
    public void AConnexusAuditRequestWithItsOriginalReportIsAStandaloneAudit()
    {
        var instruction = Read(AuditRequest);
        var read = instruction with
        {
            Content =
            [
                .. instruction.Content,
                new(IntakeEvidenceSource.PdfContent, "pch.eml, attachment Report.pdf", "Total Loss Report")
            ]
        };

        var result = Classify(read, instruction.Content);

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.NotNull(result.StandaloneAuditReport);
    }

    /// <summary>
    /// Two reports beside the Audit request are staff's to choose between,
    /// even when only one prints its outcome: the other is still a report the
    /// catalogue recognises (operator, 11 December 2026).
    /// </summary>
    [Fact]
    public void ASecondRecognisedReportThatStatesNoOutcomeLeavesTheChoiceToStaff()
    {
        var instruction = Read(AuditRequest);
        var read = instruction with
        {
            Content =
            [
                .. instruction.Content,
                new(IntakeEvidenceSource.PdfContent, "pch.eml, attachment Report.pdf", "Total Loss Report"),
                new(
                    IntakeEvidenceSource.PdfContent,
                    "pch.eml, attachment Second report.pdf",
                    "Montgomery Assessors\nConsulting Motor Engineers\nDate of Inspection: 01/12/2026")
            ]
        };

        var result = Classify(read, instruction.Content);

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.Null(result.StandaloneAuditReport);
    }

    /// <summary>A companion that is not a report does not compete with the one report.</summary>
    [Fact]
    public void ACompanionThatIsNotAReportLeavesTheOneReportIdentified()
    {
        var instruction = Read(AuditRequest);
        var read = instruction with
        {
            Content =
            [
                .. instruction.Content,
                new(IntakeEvidenceSource.PdfContent, "pch.eml, attachment Report.pdf", "Total Loss Report"),
                new(IntakeEvidenceSource.PdfContent, "pch.eml, attachment Photos.pdf", "IMG_0001.jpg\nIMG_0002.jpg")
            ]
        };

        var result = Classify(read, instruction.Content);

        Assert.Equal(CaseType.Audit, result.CaseType);
        Assert.NotNull(result.StandaloneAuditReport);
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

        Assert.Equal(CaseType.Audit, result.CaseType);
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
