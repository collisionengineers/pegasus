using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Intake.Qcl;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class QclInstructionExtractionPolicyTests
{
    [Theory]
    [InlineData("Mileage: 45,000 km", "45,000 km", 45000L)]
    [InlineData("Mileage 45 000 kms", "45 000 kms", 45000L)]
    [InlineData("Mileage: 45000", "45000", 45000L)]
    public void TheMileageKeepsItsPrintedUnit(string line, string printed, long mileage)
    {
        var result = Extract($"Dear Sirs\nRe: Mr Test Person\n{line}\nYours Faithfully\nQC Law\n");

        Assert.Equal(printed, Field(result, "Vehicle mileage").SuggestedValue);
        Assert.Equal(mileage, Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
    }

    /// <summary>
    /// A figure immediately followed by a qualifier the shared rule names is
    /// kept with that word and fills nothing (issue 2462). The word follows
    /// after one space, two spaces, a tab or a colon.
    /// </summary>
    [Theory]
    [InlineData("row-01", " ", "estimated", "estimated")]
    [InlineData("row-02", "  ", "estimated", "estimated")]
    [InlineData("row-03", "\t", "estimated", "estimated")]
    [InlineData("row-04", " : ", "estimated", "estimated")]
    [InlineData("row-05", " ", "Extrapolated", "Extrapolated")]
    [InlineData("row-06", "  ", "Extrapolated", "Extrapolated")]
    [InlineData("row-07", "\t", "Extrapolated", "Extrapolated")]
    [InlineData("row-08", " : ", "Extrapolated", "Extrapolated")]
    [InlineData("row-09", " ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-10", "  ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-11", "\t", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-12", " : ", "researched on the MOT website", "researched on the MOT website")]
    [InlineData("row-13", " ", "Not Viewed", "Not Viewed")]
    [InlineData("row-14", "  ", "Not Viewed", "Not Viewed")]
    [InlineData("row-15", " (", "estimated)", "estimated")]
    [InlineData("row-16", " [", "Extrapolated]", "Extrapolated")]
    [InlineData("row-17", "\t", "estimated\tRepair cost: 1,200", "estimated")]
    [InlineData("row-18", " ", "estimated.", "estimated")]
    [InlineData("row-19", " ", "estimated by the claimant", "estimated by the claimant")]
    public void AQualifierRightAfterAPrintedMileageIsKeptAndNeverFills(
        string scenario, string separator, string wording, string kept)
    {
        _ = scenario;
        var line = $"Mileage: 48,000 miles{separator}{wording}";
        var result = Extract($"Dear Sirs\nRe: Mr Test Person\n{line}\nYours Faithfully\nQC Law\n");

        var stored = $"48,000 miles {kept}";
        var field = Field(result, "Vehicle mileage");
        Assert.Contains(field.Candidates, candidate => candidate.Value == stored);
        Assert.Null(Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
        Assert.Equal(
            kept == "Not Viewed" ? MileageCandidateQualifier.NotReading : QualifierOf(kept),
            DocumentMileage.ReadPrinted(stored)?.Qualifier);
    }

    /// <summary>
    /// Every other shape stores exactly what it stored before: nothing,
    /// "Viewed", "Provided by", punctuation, other wording, another column or a
    /// date after the figure fills the draft with the figure alone.
    /// </summary>
    [Theory]
    [InlineData("row-01", "Mileage: 48,000 miles Viewed", "48,000 miles")]
    [InlineData("row-02", "Mileage: 48,000 miles Provided by the repairing garage", "48,000 miles")]
    [InlineData("row-03", "Mileage: 48,000 miles.", "48,000 miles")]
    [InlineData("row-04", "Mileage: 48,000 miles approx", "48,000 miles")]
    [InlineData("row-05", "Mileage: 45000 Colour: Red", "45000")]
    [InlineData("row-06", "Mileage: 45000    Colour: Red", "45000")]
    [InlineData("row-07", "Mileage: 45000 12/05/2026", "45000")]
    [InlineData("row-08", "Mileage: 45000 Estimated Repair Cost: 1,200", "45000")]
    [InlineData("row-09", "Mileage: 45000 Estimate No: 123", "45000")]
    [InlineData("row-10", "Mileage: 45000 Research: 3 hours", "45000")]
    [InlineData("row-11", "Mileage: 45000 | Date: 12 May 2026", "45000")]
    public void AnythingElseAfterAPrintedMileageStaysThePlainFigureItAlwaysWas(string scenario, string line, string stored)
    {
        _ = scenario;
        var result = Extract($"Dear Sirs\nRe: Mr Test Person\n{line}\nYours Faithfully\nQC Law\n");

        var field = Field(result, "Vehicle mileage");
        Assert.Equal(stored, field.SuggestedValue);
        Assert.Equal(
            DocumentMileage.ReadPrinted(stored)!.Value,
            Assert.IsType<InstructionDraft>(result.InstructionDraft).VehicleMileage);
    }

    private static MileageCandidateQualifier QualifierOf(string word) =>
        DocumentMileage.ReadPrinted($"1 {word}")!.Qualifier;

    [Fact]
    public void ConcatenatedLabelsKeepClaimantFieldsAndDateRolesBounded()
    {
        var result = Extract("""
            Address: Complex Reports
            Date: 06 May 2026
            Our Ref: 225880.TA
            Box Reference: QCL24257
            Report Due on: 12 May 2026
            Dear Sirs
            Re: Mr Hamza Ahmad
            Acc date04-May-2026
            Vehicle regAY19 LTW
            MakeBMW X3
            Location54 Street Austell Drive Heald Green Cheadle SK8 3EG
            Contact no07384958598
            Yours Faithfully
            QC Law
            records@qc-law.co.uk
            """);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal("Mr Hamza Ahmad", draft.ClaimantName);
        Assert.Equal("225880.TA", draft.ClaimNumber);
        Assert.Equal("AY19LTW", draft.VehicleRegistration);
        Assert.Equal("BMW X3", draft.VehicleMake);
        Assert.Null(draft.VehicleModel);
        Assert.Equal(new DateOnly(2026, 5, 4), draft.DateOfIncident);
        Assert.DoesNotContain(result.Fields, field => field.Name == "Instruction date");
        Assert.Equal("54 Street Austell Drive Heald Green Cheadle SK8 3EG", draft.InspectionAddress);
        Assert.Null(draft.InspectionDate);
        Assert.Equal("QCL24257", Field(result, "Box reference").SuggestedValue);
        Assert.Equal("12 May 2026", Field(result, "Report deadline").SuggestedValue);
    }

    [Fact]
    public void TabSeparatedExplicitModelSurvivesWithoutBleedingIntoLocation()
    {
        var result = Extract("""
            Address:	Complex Reports	Date:	01 May 2026
            Our Ref:	225873.TA
            Dear Sirs
            Re:	Mr Syed Azhar Hussain
            Acc date:	30-Apr-2026
            Vehicle reg:	LY63 XKP
            Make:	Toyota
            Model:	Prius Hybrid
            Location:	Flat 5 Dale House 204 London Road Hazel Grove Stockport SK7 4DF
            Contact no:	07497222239
            Yours Faithfully
            QC Law
            claims@qc-law.co.uk
            """);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Equal("Toyota", draft.VehicleMake);
        Assert.Equal("Prius Hybrid", draft.VehicleModel);
        Assert.Equal(
            "Flat 5 Dale House 204 London Road Hazel Grove Stockport SK7 4DF",
            draft.InspectionAddress);
    }

    [Fact]
    public void MissingReferenceAndModelAreNotBorrowedFromBoxOrMetadata()
    {
        var result = Extract("""
            Address: Complex Reports
            Date: 01 May 2026
            Box Reference: QCL24257
            Report Due on: 12 May 2026
            Dear Sirs
            Re: Mr Chaudhary Ameer
            Acc date29-Apr-2026
            Vehicle regMX67 PXS
            MakeToyota Prius
            Location34 Avon Way Colchester CO4 3TP
            Contact no07462777478
            Yours Faithfully
            QC Law
            records@qc-law.co.uk
            """);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);

        Assert.Null(draft.ClaimNumber);
        Assert.Null(draft.VehicleModel);
        Assert.Null(draft.InspectionDate);
        Assert.Equal("QCL24257", Field(result, "Box reference").SuggestedValue);
        Assert.Equal("12 May 2026", Field(result, "Report deadline").SuggestedValue);
    }

    [Fact]
    public void QcLawAndComplexReportsRemainIssuerAndIntermediary()
    {
        var result = Extract("""
            Address: Complex Reports
            Date: 01 May 2026
            Our Ref: 225871.TA
            Dear Sirs
            Re: Mr Bilal Hussain
            Acc date30-Apr-2026
            Vehicle regFG70 UJS
            MakeToyota Corolla Icon
            Location333 Brinnington Road Stockport SK5 8AF
            Contact no07400348623
            Yours Faithfully
            QC Law
            claims@qc-law.co.uk
            """);
        var roles = new QclInstructionExtractionPolicy().FieldRoles;

        Assert.Equal("QC Law", Field(result, "Document issuer").SuggestedValue);
        Assert.Equal("issuer", roles["Document issuer"].PartyRole);
        Assert.Equal("Complex Reports", Field(result, "Intermediary").SuggestedValue);
        Assert.Equal("intermediary", roles["Intermediary"].PartyRole);
        Assert.Equal("claimant", roles["Claimant name"].PartyRole);
        Assert.Equal("principal", roles["Claim reference"].ReferenceRole);
    }

    [Fact]
    public void SelectorUsesDocumentEvidenceWithoutSenderRouteActivation()
    {
        var read = Read("""
            Dear Sirs
            Re: Mr Hamza Ahmad
            Vehicle regAY19 LTW
            MakeBMW X3
            Yours Faithfully
            QC Law
            records@qc-law.co.uk
            """);

        var selection = new InstructionExtractionPolicySelector([new QclInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);

        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
        Assert.Equal("QCL", selection.Policy!.PrincipalCode);
    }

    private static InstructionExtractionResult Extract(string text) =>
        new QclInstructionExtractionPolicy().Extract(
            Read(text),
            new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero),
            new("QCL", QclInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static IntakeSourceReadResult Read(string text) => new(
        IntakeSourceReadStatus.Readable,
        [new(IntakeEvidenceSource.DocumentContent, "QCL instruction.docx", text)],
        [],
        [],
        RequiresOcr: false);

    private static InstructionReviewField Field(InstructionExtractionResult result, string name) =>
        Assert.Single(result.Fields, field => field.Name == name);
}
