using System.Globalization;
using System.Security.Cryptography;
using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake.Yml;

[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class YmlInstructionExtractionPolicyTests
{
    [ReferencePackTheory]
    [Trait("Category", "Corpus")]
    [InlineData("4a917d20cbc3", "HDUK 01.pdf", "37f70f707fa710d81c09abb3ccda02c61292a37fa3665d4dccc4ce20c6c8cfc6", "Ahmad Doshi", "HD4009", "OV20ZYT", "ToyotaCorolla", "2026-05-04", "8 Dale St, Burton-on-Trent DE14 3TE")]
    [InlineData("ccb45a5b27fc", "HDUK 02.pdf", "1567e1393f0a1d7c3cd609664b58fa4697cc30cfe57a8feb60ae741240f06e69", "Stacey Lewis", "HD4010", "RV61VBC", "BMW320", "2026-05-03", "6 Nant-Y-Gaer, Llay Wrexham, LL12 OSG")]
    [InlineData("6fa3e61e2392", "HDUK 03.pdf", "f1540a0c96e4d32d703b4faab7ed1ed2621e755d7395bd426da3288693688db2", "Lee Hornby", "HD4008", "ML16NGJ", "Land RoverRANGE ROVER SPORT SDV6 HSE", "2026-04-14", "126 Hatton Road, Chester CH1 5EF")]
    [InlineData("b46f113f3db4", "HDUK 04.pdf", "8dc9d4b59b85feb64eed9fc7a3dbc020170f002c82363372af5768411aa888b9", "Arshad Bibi", "HD3982", "CX15LKK", "VolkswagenGolf", "2026-03-20", "84 Sydney Street, Burton on Trent DE14 2QY")]
    [InlineData("8c907f0adfd0", "HDUK 05.pdf", "6708f0e9f46186a4ef7a5972271b05ac7ed8873d628b42940a5ef323bdf6d906", "Mohammed Haroon", "HD3992", "FG69DHZ", "BMW X3 M40I", "2026-04-27", "14 Outwoods Street, Burton on Trent DE14 2PJ")]
    public void HdukIssuerRemainsDistinctFromYmlPrincipal(
        string key,
        string original,
        string sha,
        string claimant,
        string reference,
        string vrm,
        string vehicle,
        string accident,
        string address)
    {
        var root = ReferencePack.Root();
        var text = File.ReadAllText(Path.Combine(root, "astra_output", "reports", "principals", "YML", "sources", $"{key}.txt"));
        Assert.Equal(
            sha,
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(
                Path.Combine(root, "principal-docs", "original-mapper-instruction-corpus", original)))));

        var result = Extract(text);

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("YML", draft.SuggestedPrincipalCode);
        Assert.Equal("HD UK Network", Assert.Single(result.Fields, field => field.Name == "Document issuer").SuggestedValue);
        Assert.Equal(claimant, draft.ClaimantName);
        Assert.Equal(reference, draft.ClaimNumber);
        Assert.Equal(vrm, draft.VehicleRegistration);
        Assert.Equal(vehicle, draft.VehicleMake);
        Assert.Equal(accident, Date(draft.DateOfIncident));
        Assert.Equal(address, draft.InspectionAddress);
        Assert.Null(draft.InspectionDate);
        Assert.Null(draft.VatStatus);
    }

    [Fact]
    public void TheVehicleRowIsReadWhenItPrintsALeftSingleQuotationMark()
    {
        var result = Extract(
            "HD UK Network\nOur Ref: HD1234\n\nDear Sirs,\n\nOur Client: Test Person\n"
            + "Our Client\u2018s Vehicle: Toyota Corolla\nRegistration: AB12 CDE\n"
            + "Date of Accident: 04/05/2026\n\nHD UK Network\n");

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("Toyota Corolla", draft.VehicleMake);
    }

    [Fact]
    public void TheMileageLineOfTheLetterBodyIsForwarded()
    {
        var result = Extract(
            "HD UK Network\nOur Ref: HD1234\n\nDear Sirs,\n\nOur Client: Test Person\n"
            + "Registration: AB12 CDE\nMileage: 45,000 km\n\nHD UK Network\n");

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(45_000L, draft.VehicleMileage);
        Assert.Equal(
            "45,000 km",
            Assert.Single(result.Fields, field => field.Name == "Vehicle mileage").SuggestedValue);
    }

    [Fact]
    public void ALetterThatClosesOnASecondPageIsRead()
    {
        var result = Extract(Pages(
            Letterhead + "Our Ref: HD1234\n\nDear Sirs,\n\nOur Client: Test Person\n"
            + "Our Client\u2019s Vehicle: Toyota Corolla\nRegistration: AB12 CDE",
            Letterhead + "Date of Accident: 04/05/2026\n\nHD UK Network\n"));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("HD1234", draft.ClaimNumber);
        Assert.Equal("Test Person", draft.ClaimantName);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("Toyota Corolla", draft.VehicleMake);
        Assert.Equal("2026-05-04", Date(draft.DateOfIncident));
        Assert.Equal(1, Assert.Single(Assert.Single(result.Fields, field => field.Name == "Vehicle registration").Candidates).Locator?.Page);
        Assert.Equal(2, Assert.Single(Assert.Single(result.Fields, field => field.Name == "Incident date").Candidates).Locator?.Page);
    }

    [Fact]
    public void PagesAreJoinedInPageOrderNotContentOrder()
    {
        // A scanned second page's text is read after the typed pages.
        var result = Extract(new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                Page(1, Letterhead + "Our Ref: HD1234\n\nDear Sirs,\n\nOur Client: Test Person"),
                Page(3, "HD UK Network\n"),
                Page(2, "Registration: AB12 CDE\nDate of Accident: 04/05/2026")
            ],
            [], [], RequiresOcr: false));

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal("2026-05-04", Date(draft.DateOfIncident));
    }

    /// <summary>A scan's second page is read like its first: a value there with a word OCR was unsure of is empty.</summary>
    [Theory]
    [InlineData(null, "2026-05-04")]
    [InlineData("04/05/2026", null)]
    public void AValueOnAScansSecondPageNeedsEveryWordSure(string? unsureWord, string? expected)
    {
        var result = ExtractScan("Registration: AB12 CDE", "Date of Accident: 04/05/2026", unsureWord);

        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal("HD1234", draft.ClaimNumber);
        Assert.Equal("AB12CDE", draft.VehicleRegistration);
        Assert.Equal(expected, Date(draft.DateOfIncident));
        var date = Assert.Single(result.Fields, field => field.Name == "Incident date");
        Assert.Equal(expected is null, date.IsUnsure);
        if (expected is not null)
        {
            Assert.Equal(2, Assert.Single(date.Candidates).Locator?.Page);
        }
    }

    /// <summary>
    /// The letterhead the second page repeats is not read, so its sure "Example
    /// Town," does not vouch for the unsure "Town" of the address below it.
    /// </summary>
    [Theory]
    [InlineData(null, "Example Street, Example Town")]
    [InlineData("Town", null)]
    public void ARepeatedLetterheadDoesNotVouchForAnUnsureWord(string? unsureWord, string? expected)
    {
        var result = ExtractScan(
            "Registration: AB12 CDE",
            "The vehicle is currently located at: Example Street, Example Town",
            unsureWord);

        Assert.Equal(expected, result.InstructionDraft?.InspectionAddress);
        Assert.Equal(expected is null, Assert.Single(result.Fields, field => field.Name == "Inspection address").IsUnsure);
    }

    /// <summary>
    /// A value that crosses the page break is judged by its own words on both
    /// pages, not by the letterhead printed between them.
    /// </summary>
    [Theory]
    [InlineData(null, "I was hit by 1 car at the roundabout")]
    [InlineData("1EX", "I was hit by 1 car at the roundabout")]
    [InlineData("roundabout", null)]
    public void AValueAcrossThePageBreakIsJudgedWithoutTheLetterheadBetween(string? unsureWord, string? expected)
    {
        var result = ExtractScan(
            "The circumstances of the accident are that I was hit by 1 car at",
            "the roundabout\nAs a result of the collision our client was injured.",
            unsureWord);

        Assert.Equal(expected, result.InstructionDraft?.AccidentCircumstances);
        Assert.Equal(expected is null, Assert.Single(result.Fields, field => field.Name == "Accident circumstances").IsUnsure);
    }

    /// <summary>A two-page scan with the letterhead on both; only the second page can hold an unsure word.</summary>
    private static InstructionExtractionResult ExtractScan(string first, string second, string? unsureWord) =>
        Extract(new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [
                OcrScan.TextPage(
                    Letterhead + "Our Ref: HD1234\n\nDear Sirs,\n\nOur Client: Test Person\n" + first,
                    null, "letter.pdf", 1),
                OcrScan.TextPage(Letterhead + second + "\n\nHD UK Network\n", unsureWord, "letter.pdf", 2)
            ],
            [], [], RequiresOcr: false));

    private const string Letterhead =
        "HD UK NETWORK\nNetwork HD UK, First Floor, Example Buildings\nExample Street, Example Town, EX1 1EX\n";

    private static InstructionExtractionResult Extract(string text) =>
        Extract(new IntakeSourceReadResult(
            IntakeSourceReadStatus.Readable,
            [new(IntakeEvidenceSource.DocumentContent, "HDUK instruction", text, IntakeSourceLocator.ForPage(1))],
            [],
            [],
            false));

    private static InstructionExtractionResult Extract(IntakeSourceReadResult read) =>
        new YmlInstructionExtractionPolicy().Extract(
            read,
            new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero),
            new("YML", YmlInstructionExtractionPolicy.DocumentProfileKeyValue, 1));

    private static IntakeContentFragment Page(int number, string text) => new(
        IntakeEvidenceSource.PdfContent, $"letter.pdf, page {number}", text, IntakeSourceLocator.ForPage(number));

    private static IntakeSourceReadResult Pages(string first, string second) => new(
        IntakeSourceReadStatus.Readable,
        [Page(1, first), Page(2, second)],
        [], [], RequiresOcr: false);

    private static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
