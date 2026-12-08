using Pegasus.Core.Intake;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// A printed mileage value kept whole, as an instruction's mileage field keeps
/// it, is judged by the rule for a report's mileage line: nothing, "Viewed" or
/// "Provided by" after the figure leave it a reading; any other words make it
/// not a reading, and "Extrapolated", "ESTIMATED" or researched name its
/// qualifier. A zero is not a reading.
/// </summary>
public sealed class DocumentMileageReadPrintedTests
{
    [Theory]
    [InlineData("bare", "48000", 48000L, null, null)]
    [InlineData("miles", "48,000 miles", 48000L, "miles", null)]
    [InlineData("km", "48 000 km", 48000L, "kilometres", null)]
    [InlineData("viewed", "48,000 miles Viewed", 48000L, "miles", "Viewed")]
    [InlineData("provided-by", "48,000 Provided by the repairing garage", 48000L, null, "Provided by the repairing garage")]
    public void NothingViewedOrProvidedByLeaveAReading(
        string scenario, string text, long value, string? unit, string? words)
    {
        _ = scenario;
        var printed = DocumentMileage.ReadPrinted(text);

        Assert.NotNull(printed);
        Assert.Equal(value, printed.Value);
        Assert.Equal(unit, printed.Unit);
        Assert.Equal(words, printed.Words);
        Assert.False(printed.NotReading);
        Assert.Equal(MileageCandidateQualifier.Reading, printed.Qualifier);
    }

    [Theory]
    [InlineData("extrapolated", "48,000 miles Extrapolated", MileageCandidateQualifier.Extrapolated)]
    [InlineData("estimated", "48,000 ESTIMATED", MileageCandidateQualifier.Estimated)]
    [InlineData("researched", "48,000 km researched on the MOT website", MileageCandidateQualifier.Researched)]
    [InlineData("not-viewed", "48,000 Not Viewed", MileageCandidateQualifier.NotReading)]
    [InlineData("based-on-mot", "48,000 Based On MOT", MileageCandidateQualifier.NotReading)]
    [InlineData("approx-after", "48,000 approx", MileageCandidateQualifier.NotReading)]
    [InlineData("est-dot", "48,000 est.", MileageCandidateQualifier.NotReading)]
    public void OtherWordsMakeItNotAReading(string scenario, string text, MileageCandidateQualifier qualifier)
    {
        _ = scenario;
        var printed = DocumentMileage.ReadPrinted(text);

        Assert.NotNull(printed);
        Assert.Equal(48000L, printed.Value);
        Assert.True(printed.NotReading);
        Assert.Equal(qualifier, printed.Qualifier);
    }

    [Fact]
    public void AZeroIsNotAReading()
    {
        var printed = DocumentMileage.ReadPrinted("0 miles");

        Assert.NotNull(printed);
        Assert.Equal(MileageCandidateQualifier.Zero, printed.Qualifier);
    }

    [Theory]
    [InlineData("blank", " ")]
    [InlineData("approx-before", "approx 48,000")]
    [InlineData("thousands-k", "48k")]
    [InlineData("words", "not recorded")]
    public void AValueThatDoesNotStartWithAFigureIsNotRead(string scenario, string text)
    {
        _ = scenario;
        Assert.Null(DocumentMileage.ReadPrinted(text));
    }

    [Theory]
    [InlineData("zero", 0L, "0", false, MileageCandidateQualifier.Zero)]
    [InlineData("blank", null, null, true, MileageCandidateQualifier.Blank)]
    [InlineData("reading", 48000L, "48,000 Estimated", false, MileageCandidateQualifier.Reading)]
    [InlineData("extrapolated", 48000L, "48,000 extrapolated", true, MileageCandidateQualifier.Extrapolated)]
    [InlineData("researched", 48000L, "Researched 48,000", true, MileageCandidateQualifier.Researched)]
    [InlineData("estimated", 48000L, "48,000 estimate", true, MileageCandidateQualifier.Estimated)]
    [InlineData("other", 48000L, "48,000 approx", true, MileageCandidateQualifier.NotReading)]
    public void TheQualifierIsTheWorksOwn(
        string scenario, long? value, string? raw, bool notReading, MileageCandidateQualifier expected)
    {
        _ = scenario;
        Assert.Equal(expected, DocumentMileage.Qualifier(value, raw, notReading));
    }
}
