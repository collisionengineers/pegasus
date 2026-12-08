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
    [InlineData("Odometer 22404 Miles Viewed \nUnroadworthy Comments", 22404L, "miles")]
    [InlineData("Odometer 2016 Miles \nUnroadworthy Comments", 2016L, "miles")]
    [InlineData("Odometer 51 200 kms Viewed", 51200L, "kilometres")]
    [InlineData("22404 Miles Viewed\nOdometer", 22404L, "miles")]
    [InlineData("Odometer 215608 Miles Provided by\nthe repairing garage ", 215608L, "miles")]
    [InlineData("Odometer 215608 Miles Provided by the repairing garage", 215608L, "miles")]
    public void LairdsOdometerReadingFillsTheMileage(string printed, long mileage, string unit)
    {
        var reading = Cells(LairdAssessment + "\n" + printed);

        Assert.Equal(mileage, reading.Mileage);
        Assert.Equal(unit, reading.MileageUnit);
    }

    [Theory]
    [InlineData("Odometer 215608 Miles Provided by\nthe repairing garage ", "Odometer 215608 Miles Provided by")]
    [InlineData("Odometer 215608 Miles Provided by the repairing garage", "Odometer 215608 Miles Provided by the repairing garage")]
    public void LairdsSecondHandQualifierKeepsPrintedWordsAndCountsAsReading(
        string printed,
        string expectedRaw)
    {
        var text = LairdAssessment + "\n" + printed;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal(expectedRaw, row.RawValue);
        Assert.Equal("215608", row.NormalizedValue);
        Assert.Equal(215608L, Cells(text).Mileage);
    }

    [Theory]
    [InlineData("Odometer 58855 Miles Extrapolated\nfrom recent MOT ")]
    [InlineData("Odometer: 131,957 miles Based On MOT")]
    [InlineData("Odometer 0 Miles Viewed")]
    [InlineData(
        "Odometer 2016 Miles \nPlease be advised that at the time of inspection, the mileage reading\nwas inaccessible.")]
    public void LairdsFigureThatIsNoReadingStaysEvidenceAndFillsNothing(string printed)
    {
        var text = LairdAssessment + "\n" + printed;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.NotNull(row.NormalizedValue);
        Assert.StartsWith("Odometer", row.RawValue, StringComparison.Ordinal);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [InlineData("Odometer Miles None Provided ")]
    [InlineData("Odometer None Provided ")]
    [InlineData("we have assumed the mileage reading displayed on the\nodometer is accurate.")]
    [InlineData("Odometer 12k Miles")]
    public void LairdsBlankOdometerReadsNoMileage(string printed)
    {
        var row = Row(Read(LairdAssessment + "\n" + printed), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Missing, row!.Disposition);
    }

    [Theory]
    [InlineData("Odometer      115,977  ESTIMATED", "")]
    [InlineData(
        "Odometer      115,977",
        "\nThe vehicle was locked, mileage researched on the MOT website\nand adjusted.")]
    public void MontgomerysEstimatedOdometerFillsNothing(string odometer, string comment)
    {
        var text = MontgomeryCosts.Replace("Odometer      115,977", odometer, StringComparison.Ordinal) + comment;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Equal("115977", row.NormalizedValue);
        var reading = Cells(text);
        Assert.Null(reading.Mileage);
        Assert.Equal(115977L, reading.CandidateMileage);
        Assert.True(reading.MileageNotReading);
    }

    [Theory]
    [InlineData("Speedo: 46954     Miles")]
    [InlineData("Speedo  46954     Miles")]
    [InlineData("Speedo 46954 Miles")]
    public void TheNarrativesSpeedoPrintsWithOrWithoutItsColon(string printed)
    {
        var text = ConnexusHeader.Replace("Speedo: 46954     Miles", printed, StringComparison.Ordinal);

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Equal(46954L, Cells(text).Mileage);
        Assert.Equal("miles", Cells(text).MileageUnit);
    }

    /// <summary>
    /// The Exclusive total-loss report prints its vehicle block as label and
    /// value rows (report ET588259), so the Speedo cell has no colon and sits
    /// mid-row beside the registration. Its figure is still the report's
    /// mileage.
    /// </summary>
    [Fact]
    public void TheExclusiveLabelRowSpeedoWithoutItsColonFillsTheMileage()
    {
        var reading = Cells(ExclusiveTotalLossCatN);

        Assert.Equal(117467L, reading.Mileage);
        Assert.Equal("miles", reading.MileageUnit);
    }

    [Theory]
    [InlineData(
        "The valuation for the purpose of this report has been calculated using an estimated mileage from the vehicles MOT\nhistory at the time of loss.")]
    [InlineData("The mileage has been calculated from online MOT data.")]
    [InlineData("The mileage has been calculated from online data.")]
    [InlineData("The mileage has been based on average mileage for the vehicle's age and type.")]
    public void ANarrativeSpeedoBesideAnEstimateSentenceFillsNothing(string sentence)
    {
        var text = ConnexusHeader + "\nENGINEER'S COMMENTS\n" + sentence;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Equal("46954", row.NormalizedValue);
        Assert.Null(Cells(text).Mileage);
    }

    private static readonly string[] NotAReadingWords = ["Not Viewed", "Unverified", "approx", "est.", "Extrapolated", "ESTIMATED"];

    private static readonly string[] ReadingWords = ["", "Viewed", "Provided by the repairing garage"];

    private static readonly string[] MileageFamilies = ["narrative", "laird", "montgomery", "sprint", "audaglass"];

    public static TheoryData<string, string> NotAReadingRows() => Rows(NotAReadingWords);

    public static TheoryData<string, string> ReadingRows() => Rows(ReadingWords);

    [Theory]
    [MemberData(nameof(NotAReadingRows))]
    public void AnyOtherWordsAfterTheFigureMakeItEvidenceOnEveryFamily(string family, string words)
    {
        var text = WithWordsAfterTheFigure(family, words);

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.NotNull(row.NormalizedValue);
        Assert.Contains(words, row.RawValue, StringComparison.Ordinal);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [MemberData(nameof(ReadingRows))]
    public void NothingViewedOrProvidedByAfterTheFigureLeavesItAReadingOnEveryFamily(string family, string words)
    {
        var text = WithWordsAfterTheFigure(family, words);

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Usable, row!.Disposition);
        Assert.Contains(words, row.RawValue, StringComparison.Ordinal);
        Assert.NotNull(Cells(text).Mileage);
    }

    [Fact]
    public void AFigureThatIsNoReadingIsToldApartFromTwoReadingsThatDisagree()
    {
        var disagree = Read(LairdAssessment + "\nOdometer 22404 Miles Viewed\nOdometer 30100 Miles Viewed");
        var notAReading = Read(LairdAssessment + "\nOdometer 22404 Miles Viewed\nOdometer 30100 Miles Extrapolated");

        var disagreeing = disagree.Candidates.Where(row => row.Field == ThirdPartyReportFields.Mileage).ToList();
        Assert.Equal(2, disagreeing.Count);
        Assert.All(disagreeing, row => Assert.Equal(SourceCandidateDisposition.Conflicting, row.Disposition));
        var rows = notAReading.Candidates.Where(row => row.Field == ThirdPartyReportFields.Mileage).ToList();
        Assert.Equal(
            SourceCandidateDisposition.Ambiguous,
            Assert.Single(rows, row => row.NormalizedValue == "30100").Disposition);
        Assert.Equal(
            SourceCandidateDisposition.Conflicting,
            Assert.Single(rows, row => row.NormalizedValue == "22404").Disposition);
    }

    [Fact]
    public void ASentenceOnAnotherPageSayingTheMileageWasNotReadFillsNothing()
    {
        var result = ThirdPartyReportExtraction.Extract(
            Readable(
            [
                (1, LairdAssessment + "\nOdometer 2016 Miles"),
                (2, "Please be advised that at the time of inspection, the mileage reading\nwas inaccessible.")
            ]),
            Context());

        var row = Row(result, ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Equal("2016", row.NormalizedValue);
    }

    private static TheoryData<string, string> Rows(string[] words)
    {
        var rows = new TheoryData<string, string>();
        foreach (var family in MileageFamilies)
        {
            foreach (var word in words)
            {
                rows.Add(family, word);
            }
        }

        return rows;
    }

    /// <summary>Each family's own mileage line with the words printed after it.</summary>
    private static string WithWordsAfterTheFigure(string family, string words)
    {
        var after = words.Length == 0 ? string.Empty : " " + words;
        return family switch
        {
            "narrative" => ConnexusHeader.Replace(
                "Speedo: 46954     Miles", "Speedo: 46954     Miles" + after, StringComparison.Ordinal),
            "laird" => LairdAssessment + "\nOdometer 46954 Miles" + after,
            "montgomery" => MontgomeryCosts.Replace(
                "Odometer      115,977", "Odometer      115,977 " + after, StringComparison.Ordinal),
            "sprint" => SPrintTotals + "\nMileage       :  46954 Miles" + after,
            "audaglass" => AudaglassReport.Replace("Miles 40,881", "Miles 40,881" + after, StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, null)
        };
    }

    /// <summary>
    /// Our own report, laid out as Pegasus prints it (FAO The Court, Vehicle
    /// Data, Statement of Truth, our address). The details are invented.
    /// </summary>
    private const string OurOwnReport = """
        FAO The Court
        Date:Date: 07/10/2026
        Our Ref: pch260001
        Your Ref: 500001
        REPAIRABLE REPORT
        Dear Sirs
        RE: Road traffic Accident: Example Claimant: 06/10/2026
        Make EXAMPLE Registration AB12CDE
        Model EXAMPLE MODEL Status Repair
        Repair Cost £2,108.75 Legal Status Roadworthy
        NATURE OF INCIDENT
        The vehicle has suffered light to moderate collision/impact damage to the rear.
        Vehicle Data
        Retail Value £10,529.00
        Trade Value £9,266.00
        VIN VF1AAA00012345678
        Odometer 37092
        Engine 999
        Fuel Petrol
        Statement of Truth
        Parts prices are subject to fluctuation and further damage may be found upon dismantling the vehicle. Our valuation is based on the mileage information provided.
        Yours faithfully
        Example Engineer
        engineers@collisionengineers.co.uk
        """;

    /// <summary>
    /// An Audaglass GtEstimate engineer report in the real layout, with
    /// invented details. Shared with the filing and Case-suggestion tests.
    /// </summary>
    internal const string AudaglassReport = """
        Engineer Report w/o Images
        Claim Number: VMG-100001
        Created: 02/12/2026 Page 1 | 7 Claim Id: 3000001
        Claim Summary
        Company Work Provider
        EXAMPLE WORK PROVIDER LIMITED Work Provider 010
        Accident Date Repairer
        17/09/2026 EXAMPLE REPAIRER LTD
        Addresses
        Eng. Company
        AUDAGLASS ENGINEERING LTD, 1 EXAMPLE CLOSE, CV1 1AA, COVENTRY
        Estimate Details
        Estimate ID Estimate Version
        CLM3000001 1
        Estimate Status Status Date
        Authorised 17/11/2026 08:54
        First Rec. Date Engineer
        23/09/2026 16:41 Example Engineer
        Repair&Vehicle Details
        Vehicle Details
        Miles 40,881
        Make - Model FORD FOCUS (C) 4/5D/SBREAK (14-18)
        Registration No AB16CDE
        VIN WF0AXXGCDA1A23456
        Market Value £15,170.00
        GtEstimate Web | Estimate ID: CLM3000001
        """;

    /// <summary>
    /// The pages the real Audaglass report prints after its vehicle block:
    /// the repair totals, the customer's share, and its photographs by file
    /// name (one of them a scanned invoice).
    /// </summary>
    internal const string AudaglassTotalsAndPhotographs = """
        Summary Calculation
        Parts Total £1,373.97
        Total Excl. VAT
        VAT @20%
        Total Inc. VAT
        Grand Total (16.71%Total vs. Market value) £3,719.64
        Additional Repair Details
        Customer Responsability
        VAT Registered No
        VAT Portion Payable (0.00%) £0.00
        Excess £0.00
        Contributions £0.00
        Total £0.00
        Images
        Name
        EXAMPLE INVOICE_41.jpg
        Uploaded On
        11/11/2026 11:14
        Name
        DSC09795.JPG
        Uploaded On
        27/10/2026 10:56
        """;

    [Fact]
    public void OurOwnReportIsNeverReadAsAReport()
    {
        var result = Read(OurOwnReport);

        Assert.Null(result.Selection.Family);
        Assert.Null(result.Candidate);
        Assert.DoesNotContain("Collision Engineers", ThirdPartyReportProfiles.KnownIssuers);
    }

    [Fact]
    public void OurOwnTotalLossReportWithItsFeeNoteIsNeverReadAsAReport()
    {
        var text = OurOwnReport.Replace("REPAIRABLE REPORT", "TOTAL LOSS REPORT", StringComparison.Ordinal)
            + "\nFee Note\nAgreed Fee: £150.00\nSub Total: £150.00\nVAT: £30.00\nTotal Due: £180.00"
            + "\nPlease make cheques payable to Collision Engineers and quote reference pch260001."
            + "\nThis is not a tax invoice – a receipted invoice will follow upon payment.";

        var result = Read(text);

        Assert.Null(result.Selection.Family);
        Assert.Null(result.Candidate);
    }

    [Theory]
    [InlineData("Miles 40,881", 40881L, "miles")]
    [InlineData("Miles 40 881 kms", 40881L, "kilometres")]
    public void AudaglassReportFillsTheOriginalReportCells(string printed, long mileage, string unit)
    {
        var text = AudaglassReport.Replace("Miles 40,881", printed, StringComparison.Ordinal);

        var result = Read(text);
        var reading = Cells(text);

        Assert.Equal(ThirdPartyReportFamily.Audaglass, result.Selection.Family);
        Assert.Equal("Audaglass Engineering Ltd", reading.Assessor);
        Assert.Equal("2026-12-02", reading.ReportDate);
        Assert.Equal(mileage, reading.Mileage);
        Assert.Equal(unit, reading.MileageUnit);
        // The report prints no roadworthiness or outcome cell.
        Assert.Null(reading.Roadworthiness);
        Assert.Null(reading.Outcome);
        Assert.Equal("AB16CDE", Value(result, ThirdPartyReportFields.Registration, string.Empty));
        Assert.Equal("VMG-100001", Value(result, ThirdPartyReportFields.ClaimReference, "your-ref"));
    }

    /// <summary>
    /// The Audaglass shapes the filing tests use, built from
    /// <see cref="AudaglassReport"/>.
    /// </summary>
    internal static string AudaglassShape(string shape) => shape switch
    {
        "report" => AudaglassReport,
        "photographs" => AudaglassReport + "\nImages\nName\nDSC09795.JPG\nUploaded On\n27/10/2026 10:56"
            + "\nName\nDSC09796.JPG\nUploaded On\n27/10/2026 10:56",
        "total-loss" => AudaglassReport.Replace(
            "Market Value £15,170.00", "Market Value £15,170.00 Total loss Yes", StringComparison.Ordinal),
        "totals" => AudaglassReport + "\n" + AudaglassTotalsAndPhotographs,
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
    };

    /// <summary>
    /// Whatever type an Audaglass report is filed with, its mileage is read
    /// from the same text.
    /// </summary>
    [Theory]
    [InlineData("report")]
    [InlineData("photographs")]
    [InlineData("total-loss")]
    [InlineData("totals")]
    public void AudaglassMileageIsReadFromEveryFilingShape(string shape)
    {
        var text = AudaglassShape(shape);

        Assert.Equal(ThirdPartyReportFamily.Audaglass, Read(text).Selection.Family);
        Assert.Equal(40881L, Cells(text).Mileage);
    }

    [Fact]
    public void AudaglassIsOfferedInTheAssessorList() =>
        Assert.Contains("Audaglass Engineering Ltd", ThirdPartyReportProfiles.KnownIssuers);

    [Theory]
    [InlineData("Market Value £15,170.00 Total loss No")]
    [InlineData("Market Value £15,170.00 Total loss Yes")]
    public void AudaglassReportWithItsTotalsAndPhotographsIsSelectedAlone(string marketValue)
    {
        var text = AudaglassReport.Replace("Market Value £15,170.00", marketValue, StringComparison.Ordinal)
            + "\n" + AudaglassTotalsAndPhotographs;

        var result = Read(text);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Audaglass, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
        Assert.Equal(40881L, Cells(text).Mileage);
    }

    [Theory]
    [InlineData("The mileage has been calculated from online MOT data.")]
    [InlineData("The mileage has been calculated from online data.")]
    [InlineData("The mileage has been based on average mileage for the vehicle's age and type.")]
    public void AudaglassFigureBesideANotAReadingSentenceFillsNothing(string sentence)
    {
        var text = AudaglassReport + "\n" + sentence;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [InlineData("Estimate Report w/o images\nEstimate Details\nVehicle Details\nMiles 40,881\nGtEstimate Web")]
    [InlineData("Authority Note\nAuthority Details\nClaim Summary\nVehicle Details\nVIN Mileage Colour\nWF0AXXGCDA1A23456 40881\nEstimate Summary")]
    public void NonReportDocumentsDoNotMatchTheAudaglassSignature(string text)
    {
        var result = Read(text);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Null(result.Selection.Family);
    }
}
