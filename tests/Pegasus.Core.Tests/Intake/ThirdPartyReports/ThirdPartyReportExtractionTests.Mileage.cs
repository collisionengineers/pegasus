using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>
/// The odometer figure, its unit and the words that say whether it was read
/// from the vehicle, in the layouts the real reports print.
/// </summary>
public sealed partial class ThirdPartyReportExtractionTests
{
    [Theory]
    [InlineData("viewed", "Odometer 22404 Miles Viewed \nUnroadworthy Comments", 22404L, "miles")]
    [InlineData("unqualified", "Odometer 2016 Miles \nUnroadworthy Comments", 2016L, "miles")]
    [InlineData("kilometres", "Odometer 51 200 kms Viewed", 51200L, "kilometres")]
    [InlineData("value-above", "22404 Miles Viewed\nOdometer", 22404L, "miles")]
    [InlineData("second-hand-wrapped", "Odometer 215608 Miles Provided by\nthe repairing garage ", 215608L, "miles")]
    [InlineData("second-hand", "Odometer 215608 Miles Provided by the repairing garage", 215608L, "miles")]
    public void LairdsOdometerReadingFillsTheMileage(string name, string printed, long mileage, string unit)
    {
        Assert.NotEmpty(name);

        var reading = Cells(LairdAssessment + "\n" + printed);

        Assert.Equal(mileage, reading.Mileage);
        Assert.Equal(unit, reading.MileageUnit);
    }

    [Theory]
    [InlineData("wrapped", "Odometer 215608 Miles Provided by\nthe repairing garage ", "Odometer 215608 Miles Provided by")]
    [InlineData("single-line", "Odometer 215608 Miles Provided by the repairing garage", "Odometer 215608 Miles Provided by the repairing garage")]
    public void LairdsSecondHandQualifierKeepsPrintedWordsAndCountsAsReading(
        string name,
        string printed,
        string expectedRaw)
    {
        Assert.NotEmpty(name);
        var text = LairdAssessment + "\n" + printed;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal(expectedRaw, row.RawValue);
        Assert.Equal("215608", row.NormalizedValue);
        Assert.Equal(215608L, Cells(text).Mileage);
    }

    [Theory]
    [InlineData("extrapolated", "Odometer 58855 Miles Extrapolated\nfrom recent MOT ")]
    [InlineData("based-on-mot", "Odometer: 131,957 miles Based On MOT")]
    [InlineData("zero", "Odometer 0 Miles Viewed")]
    [InlineData(
        "inaccessible",
        "Odometer 2016 Miles \nPlease be advised that at the time of inspection, the mileage reading\nwas inaccessible.")]
    public void LairdsFigureThatIsNoReadingStaysEvidenceAndFillsNothing(string name, string printed)
    {
        Assert.NotEmpty(name);
        var text = LairdAssessment + "\n" + printed;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.NotNull(row.NormalizedValue);
        Assert.StartsWith("Odometer", row.RawValue, StringComparison.Ordinal);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [InlineData("blank", "Odometer Miles None Provided ")]
    [InlineData("none", "Odometer None Provided ")]
    [InlineData("boilerplate", "we have assumed the mileage reading displayed on the\nodometer is accurate.")]
    [InlineData("shorthand", "Odometer 12k Miles")]
    public void LairdsBlankOdometerReadsNoMileage(string name, string printed)
    {
        Assert.NotEmpty(name);

        var row = Row(Read(LairdAssessment + "\n" + printed), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Missing, row!.Disposition);
    }

    [Theory]
    [InlineData("estimated", "Odometer      115,977  ESTIMATED", "")]
    [InlineData(
        "researched",
        "Odometer      115,977",
        "\nThe vehicle was locked, mileage researched on the MOT website\nand adjusted.")]
    public void MontgomerysEstimatedOdometerFillsNothing(string name, string odometer, string comment)
    {
        Assert.NotEmpty(name);
        var text = MontgomeryCosts.Replace("Odometer      115,977", odometer, StringComparison.Ordinal) + comment;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Equal("115977", row.NormalizedValue);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [InlineData(
        "vehicle-mot",
        "The valuation for the purpose of this report has been calculated using an estimated mileage from the vehicles MOT\nhistory at the time of loss.")]
    [InlineData("online-mot", "The mileage has been calculated from online MOT data.")]
    public void ANarrativeSpeedoBesideAnEstimateSentenceFillsNothing(string name, string sentence)
    {
        Assert.NotEmpty(name);
        var text = ConnexusHeader + "\nENGINEER'S COMMENTS\n" + sentence;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Equal("46954", row.NormalizedValue);
        Assert.Null(Cells(text).Mileage);
    }
}
