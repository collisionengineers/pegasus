using Pegasus.Core.Intake;
using Pegasus.Core.Tests.Support;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// A value a scan prints and OCR was unsure of is no value, but it is still
/// printed: nothing weaker fills its field, and another value read for the
/// field is disputed by it.
/// </summary>
[Collection(ParserRegexBudgetSerialTests.Name)]
public sealed class UnsureOcrValueTests
{
    private const string Heading = "ENGINEER NOTIFICATION\nQDOS\nClaimant Name: Review Claimant\n";

    private const string LetterDocument = "attachment 1: 100_1_LtrtoEngineerIn.pdf";

    [Fact]
    public void AnUnsureRegistrationIsNotReplacedByTheThirdPartys()
    {
        var letter = OcrScan.TextPage(Heading + "Registration: V2 MTM\nTP Registration: KU66XUM", unsureWord: "MTM");

        var result = Extract(letter);

        AssertUnsure(result, "Vehicle registration");
        Assert.Null(result.InstructionDraft?.VehicleRegistration);
        Assert.Contains("Vehicle registration", result.MissingFields);
        Assert.Null(Keys(letter).NormalizedVrm);
    }

    /// <summary>The vehicle row ends in a registration, which stands in only for a letter that labels none.</summary>
    [Fact]
    public void AnUnsureRegistrationIsNotReplacedByTheVehicleRows()
    {
        var result = Extract(OcrScan.TextPage(
            Heading + "Our Client’s Vehicle: FORD FOCUS KU66XUM\nRegistration: V2 MTM", unsureWord: "MTM"));

        AssertUnsure(result, "Vehicle registration");
        Assert.Null(result.InstructionDraft?.VehicleRegistration);
    }

    [Theory]
    [InlineData("Claim number", "Our Ref: 12345/1\nClaim Number: 12345/7", "12345/7")]
    [InlineData("Claim number", "Claim Number: 12345/7\nOur Ref: 12345/1", "12345/7")]
    [InlineData("Vehicle registration", "Registration: AB12 CDE\nVehicle Registration: XY34 ZZZ", "ZZZ")]
    [InlineData("Date of incident", "Date of Incident: 04/03/2031\nAccident Date: 05/03/2031", "05/03/2031")]
    public void ASureValueAnUnsureOneDisputesIsNoValueAndNoKey(string field, string rows, string unsureWord)
    {
        var letter = OcrScan.TextPage(Heading + rows, unsureWord);

        AssertUnsure(Extract(letter), field);
        var keys = Keys(letter);
        object? key = field switch
        {
            "Claim number" => keys.DurableClaimToken,
            "Vehicle registration" => keys.NormalizedVrm,
            _ => keys.IncidentDate
        };
        Assert.Null(key);
        // The dispute is that field's alone.
        Assert.Equal("CLAIMANT", keys.NormalizedSurname);
    }

    [Fact]
    public void AnUnsureReadingOfTheSameValueLeavesItStanding()
    {
        var letter = OcrScan.TextPage(
            Heading + "Registration: AB12 CDE\nVehicle Registration: AB12CDE", unsureWord: "AB12CDE");

        Assert.Equal("AB12CDE", Extract(letter).InstructionDraft?.VehicleRegistration);
        Assert.Equal("AB12CDE", Keys(letter).NormalizedVrm);
    }

    [Theory]
    [InlineData("07700900123", null)]
    [InlineData(null, "07700900123")]
    public void TheHomeNumberDoesNotStandInForAnUnsureMobile(string? unsureWord, string? expected)
    {
        var result = Extract(OcrScan.TextPage(
            Heading + "Home Tel: 01514960123\nMobile: 07700900123", unsureWord));

        Assert.Equal(expected, result.InstructionDraft?.ClaimantContactNumber);
    }

    [Theory]
    [InlineData("Direct", false)]
    [InlineData(null, true)]
    public void TheHastingsNoteDoesNotAnswerForAnUnsureRepresentative(string? unsureWord, bool read)
    {
        var result = Extract(OcrScan.TextPage(
            Heading + "TP Representative Name: Hastings Direct\nPlease note this is a Hastings Insurance case.",
            unsureWord,
            LetterDocument));

        Assert.Equal(read, result.Fields.Any(field => field.Name == "Third party insurer"));
    }

    private static void AssertUnsure(InstructionExtractionResult result, string name)
    {
        var field = Assert.Single(result.Fields, field => field.Name == name);
        Assert.True(field.IsUnsure);
        Assert.False(field.HasConflict);
        Assert.Null(field.SuggestedValue);
        Assert.Empty(field.Candidates);
    }

    private static InstructionExtractionResult Extract(IntakeContentFragment letter) =>
        new QdosInstructionExtractionPolicy().Extract(
            Read(letter),
            new(new DateTimeOffset(2031, 5, 6, 10, 30, 0, TimeSpan.Zero)),
            new("QDOS", PrincipalMailRoutePolicy.Key, PrincipalMailRoutePolicy.Version));

    private static CaseMatchKeys Keys(IntakeContentFragment letter) =>
        new PrincipalCaseMatchPolicy(new QdosInstructionExtractionPolicy()).ExtractMatchKeys(Read(letter));

    private static IntakeSourceReadResult Read(IntakeContentFragment letter) =>
        new(IntakeSourceReadStatus.Readable, [letter], [], [], RequiresOcr: false);
}
