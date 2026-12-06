using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

public sealed class InstructionMileageReviewTests
{
    [Theory]
    [InlineData("50921 Miles", 50921L, true)]
    [InlineData("12,345", 12345L, true)]
    [InlineData("80467 km", 80467L, true)]
    [InlineData("50921 Miles", 50922L, false)]
    [InlineData("unknown", 50921L, false)]
    public void AReviewMatchesTheParsedNumber(string printed, long value, bool matches)
    {
        var candidate = new InstructionFieldCandidate(printed, IntakeEvidenceSource.PdfContent, "instruction");
        Assert.Equal(matches, InstructionDraftFields.MileageMatches(candidate, value));
    }
}
