using System.Security.Cryptography;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Kbs;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class KbsInstructionExtractionPolicyTests
{
    [ReferencePackTheory]
    [Trait("Category", "Corpus")]
    [InlineData("07dc1024aa79-KBS_01.docx.txt", "KBS 01.docx", "bcc96a21cb4418349f0a720c1b64545560b058d8ea7d19162bd2e8d1b2397730", "Mr Muzamal Hussain", "-.303671", "VX17GBU", "Toyota", "2026-05-02", "38 Highfield Avenue Stoke-on-Trent ST3 5LZ", "07595 531 859")]
    [InlineData("0e2f8b069759-KBS_02.pdf.txt", "KBS 02.pdf", "882c6ed6d2c78599b1d5bab4013a25288f1d9cc64b9c3ab0b58b4e68df5e7db8", "Mr Obaider Khan", "AA.506044", "KA58MMM", "Toyota", "2026-05-03", "7-8 Sydney Rd, Birmingham, B9 4QB", "0121 448 3037")]
    [InlineData("1727f4662ea0-KBS_03.pdf.txt", "KBS 03.pdf", "ab970f4d2b22e4665ba0240f26129f3247e7a091822e734c0a129b7c5b99f22f", "Mr Saeed Ahmed", "SK.506039", "DX18FCG", "Toyota", "2026-03-27", "85 Hamilton Road, Stoke-on-Trent, ST3 4RP", "07583115768")]
    [InlineData("bd8a5f25e061-KBS_04.pdf.txt", "KBS 04.pdf", "cbc01789c2808a572006880a02bc97962c3a57252e23b94061bc5a35d0c87b0e", "Mr Khayam Ahmed", "AA.303669", "GL18EVC", "Volkswagen", "2026-05-01", "295 Uttoxeter Road Stoke-On-Trent ST3 5LQ", "07595 531 859")]
    [InlineData("dfd09f1ccfaa-KBS_05.pdf.txt", "KBS 05.pdf", "7bdd91f82cb2877de5e231bdacf2335f65b8d2e3308c96f479c39eb1a8d4c3fe", "Mr Aasam Fareed", "AA.506036", "LO21GNN", "Audi", "2026-04-30", "85 Seddon Road, Stoke-on-Trent, ST3 5PA", "07583115768")]
    public void RecordedInstructionsPreserveExplicitRolesAndUnavailableFields(string extractedFile, string originalFile,
        string sha256, string claimant, string reference, string registration, string make, string incidentDate,
        string location, string contact)
    {
        var root = ReferencePack.Root();
        var text = File.ReadAllText(Path.Combine(root, "astra_output", "extractions", "text", extractedFile));
        var original = File.ReadAllBytes(Path.Combine(root, "principal-docs", "original-mapper-instruction-corpus", originalFile));
        Assert.Equal(sha256, Convert.ToHexStringLower(SHA256.HashData(original)));
        var result = Extract(text);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(claimant, draft.ClaimantName);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(registration, draft.VehicleRegistration);
        Assert.Equal(make, draft.VehicleMake);
        Assert.Null(draft.VehicleModel);
        Assert.Equal(incidentDate, Date(draft.DateOfIncident));
        Assert.Equal(location, draft.InspectionAddress);
        Assert.Equal(contact, Field(result, "Inspection contact").SuggestedValue);
        Assert.NotNull(draft.AccidentCircumstances);
        Assert.Null(draft.InspectionDate);
        Assert.Null(draft.VatStatus);
    }

    [Fact]
    public void TheVehicleRowIsReadWhenItPrintsALeftSingleQuotationMark()
    {
        var result = Extract(
            "Our Ref: AA.123456\n\nDear Sirs,\n\nOur Client: Mr Test Person\n"
            + "Our Client\u2018s Vehicle: Toyota\nRegistration: AB12 CDE\n"
            + "Date of Accident: 02/05/2026\n\nKNIGHTSBRIDGE SOLICITORS\n");

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("Toyota", draft.VehicleMake);
    }

    /// <summary>
    /// A print with no letterhead that runs onto a second page before its
    /// closing line (#2935): "knightsbridge" is only the e-mail address until
    /// then. Each value keeps the page it is printed on.
    /// </summary>
    [Fact]
    public void ALetterWithoutItsLetterheadIsReadWhenTheSignOffFallsOnTheNextPage()
    {
        var read = Pages(
            ("letter.pdf", 1,
                "E-Mail:\nprelit.team@knightsbridgesolicitors.co.uk\nOur Ref: -.900001\n21 December 2026\nDear Sirs,\n"
                + "Our Client : Mr Test Person\nOur Client\u2019s Vehicle : TOYOTA\nRegistration : AB12CDE\n"
                + "Date of Accident : 02/05/2026\nThe vehicle is currently located at: 1 Example Road, Testtown, ZZ1 1ZZ"),
            ("letter.pdf", 2,
                "Please contact the following number to arrange inspection: 07000 000 000\nYours faithfully\nKNIGHTSBRIDGE SOLICITORS"));

        var selected = new InstructionExtractionPolicySelector([new KbsInstructionExtractionPolicy()])
            .Select(read, InstructionDocumentSignature.InstructionRole);
        Assert.Equal("KBS", selected.Policy?.PrincipalCode);

        var result = Extract(read);
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("Mr Test Person", draft.ClaimantName);
        Assert.Equal("-.900001", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("TOYOTA", draft.VehicleMake);
        Assert.Equal("2026-05-02", Date(draft.DateOfIncident));
        Assert.Equal("1 Example Road, Testtown, ZZ1 1ZZ", draft.InspectionAddress);
        Assert.Equal("07000 000 000", Field(result, "Inspection contact").SuggestedValue);
        Assert.Equal(1, Assert.Single(Field(result, "Vehicle registration").Candidates).Locator?.Page);
        Assert.Equal(2, Assert.Single(Field(result, "Inspection contact").Candidates).Locator?.Page);
    }

    /// <summary>
    /// A value that runs onto the next page is judged by both pages' words: one
    /// OCR was unsure of on the second page leaves the field empty.
    /// </summary>
    [Theory]
    [InlineData(null, "1 Example Road, Testtown, ZZ1 1ZZ")]
    [InlineData("Testtown,", null)]
    [InlineData("Road,", null)]
    public void AScannedValueThatRunsOntoTheNextPageNeedsEveryWordSure(string? unsureWord, string? expected)
    {
        var result = Extract(new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                OcrScan.TextPage(
                    "Our Ref: AA.900004\nDear Sirs,\nOur Client : Mr Test Person\nRegistration : AB12CDE\n"
                    + "The vehicle is currently located at: 1 Example Road,",
                    unsureWord, "letter.pdf", 1),
                OcrScan.TextPage(
                    "Testtown, ZZ1 1ZZ\nPlease contact the following number to arrange inspection: 07000 000 000\n"
                    + "Yours faithfully\nKNIGHTSBRIDGE SOLICITORS",
                    unsureWord, "letter.pdf", 2)
            ],
            [], [], RequiresOcr: false));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(expected, draft.InspectionAddress);
        Assert.Equal(expected is null, Field(result, "Inspection address").IsUnsure);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("07000 000 000", Field(result, "Inspection contact").SuggestedValue);
        if (expected is not null)
        {
            Assert.Equal(1, Assert.Single(Field(result, "Inspection address").Candidates).Locator?.Page);
        }
    }

    [Fact]
    public void ASecondPageHoldingOnlyTheSignOffThePageOneHeadingRepeatsIsRead()
    {
        var result = Extract(Pages(
            ("letter.pdf", 1,
                "KNIGHTSBRIDGE SOLICITORS\nOur Ref: AA.900004\nDear Sirs,\nOur Client : Mr Test Person\n"
                + "Registration : AB12CDE\nYours faithfully"),
            ("letter.pdf", 2, "KNIGHTSBRIDGE SOLICITORS")));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("AA.900004", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
    }

    [Theory]
    [InlineData("KNIGHTSBRIDGE SOLICITORS")]
    [InlineData("Our Ref: COVER\nKNIGHTSBRIDGE SOLICITORS")]
    [InlineData("Dear Sirs,\nPlease find enclosed.\nKNIGHTSBRIDGE SOLICITORS")]
    [InlineData("Dear Sirs,\nPlease find enclosed.")]
    public void ACoverPageDoesNotHideOrRenameTheLetterBehindIt(string cover)
    {
        var result = Extract(Pages(
            ("letter.pdf", 1, cover),
            ("letter.pdf", 2,
                "Our Ref: AA.900003\nDear Sirs,\nOur Client : Mr Test Person\nRegistration : AB12CDE\n"
                + "Yours faithfully\nKNIGHTSBRIDGE SOLICITORS")));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("AA.900003", draft.ClaimNumber);
        Assert.Equal("Mr Test Person", draft.ClaimantName);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal(2, Assert.Single(Field(result, "Vehicle registration").Candidates).Locator?.Page);
        Assert.Equal(2, Assert.Single(Field(result, "Claim reference").Candidates).Locator?.Page);
    }

    [Fact]
    public void AnotherDocumentsSignOffDoesNotCloseALetter()
    {
        var result = Extract(Pages(
            ("letter.pdf", 1, "Our Ref: AA.900002\nDear Sirs,\nRegistration : AB12CDE\nYours faithfully"),
            ("other.pdf", 1, "KNIGHTSBRIDGE SOLICITORS")));

        Assert.Null(result.InstructionDraft?.VehicleRegistration);
    }

    private static IntakeSourceReadResult Pages(params (string Document, int Page, string Text)[] pages) => new(
        IntakeSourceReadStatus.Readable,
        [.. pages.Select(page => new IntakeContentFragment(IntakeEvidenceSource.PdfContent, $"{page.Document}, page {page.Page}", page.Text, IntakeSourceLocator.ForPage(page.Page)))],
        [], [], RequiresOcr: false);

    private static InstructionExtractionResult Extract(IntakeSourceReadResult read) => new KbsInstructionExtractionPolicy().Extract(
        read, new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero), new("KBS", KbsInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static InstructionExtractionResult Extract(string text) => new KbsInstructionExtractionPolicy().Extract(
        new(IntakeSourceReadStatus.Readable, [new(IntakeEvidenceSource.DocumentContent, "KBS instruction", text, IntakeSourceLocator.ForPage(1))], [], [], RequiresOcr: false),
        new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero), new("KBS", KbsInstructionExtractionPolicy.DocumentProfileKeyValue, 1));
    private static InstructionReviewField Field(InstructionExtractionResult result, string name) => Assert.Single(result.Fields, field => field.Name == name);
    private static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
