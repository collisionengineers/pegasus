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
        var reading = Cells(text);
        Assert.Null(reading.Mileage);
        Assert.Equal(115977L, reading.CandidateMileage);
        Assert.True(reading.MileageNotReading);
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

    private const string CollisionEngineersReport = """
        FAO The Court
        Date:Date: 07/10/2026
        Our Ref: pch262586
        Your Ref: 584414
        REPAIRABLE REPORT
        Dear Sirs
        RE: Road traffic Accident: Example Claimant: 06/10/2026
        Make RENAULT Registration E5LUC
        Model CLIO S EDITION TCE Status Repair
        Repair Cost £2,108.75 Legal Status Roadworthy
        Engineer Value £10,529.00 Impact Magnitude Light to Moderate
        NATURE OF INCIDENT
        The vehicle has suffered light to moderate collision/impact damage to the rear.
        Vehicle Data
        Retail Value £10,529.00
        Trade Value £9,266.00
        Engineer's Value £10,529.00
        VIN VF1RJA00065983069
        Odometer 37092
        Engine 999
        Fuel Petrol
        Repair Cost Calculations
        Hours 10.20
        Hourly Rate £55.00
        Total Labour £561.00
        Parts £453.16
        Paint/Materials £640.57
        Specialist/Other £102.56
        Sub total £1,757.29
        Vat £351.46
        Total Estimated Cost £2,108.75
        Statement of Truth
        Yours faithfully
        Example Engineer - M.Inst.IAEA
        engineers@collisionengineers.co.uk
        """;

    private const string AudaglassReport = """
        Engineer Report w/o Images
        Claim Number: VMG-106977
        Created: 02/12/2026 Page 1 | 7 Claim Id: 3017482
        Claim Summary
        Company Work Provider
        VMOBILITY GROUP LIMITED Work Provider 010
        Accident Date Repairer
        17/09/2026 EXAMPLE REPAIRER LTD
        Addresses
        Eng. Company
        AUDAGLASS ENGINEERING LTD, 85 TOWPATH CLOSE LONGFORD, CV6 6RG, COVENTRY
        Estimate Details
        Estimate ID Estimate Version
        CLM3017482 1
        Estimate Status Status Date
        Authorised 17/11/2026 08:54
        First Rec. Date Engineer
        23/09/2026 16:41 Example Engineer
        Repair&Vehicle Details
        Vehicle Details
        Miles 40,881
        Make - Model FORD FOCUS (C) 4/5D/SBREAK (14-18)
        Registration No SL16UPK
        VIN WF05XXGCC5GC70125
        Market Value £15,170.00
        GtEstimate Web | Estimate ID: CLM3017482
        """;

    [Theory]
    [InlineData("miles", "Odometer 37092", 37092L, "miles")]
    [InlineData("kms", "Odometer 37 092 kms", 37092L, "kilometres")]
    public void CollisionEngineersReportReadsOdometerAndOriginalCells(
        string name,
        string printed,
        long mileage,
        string unit)
    {
        Assert.NotEmpty(name);
        var text = CollisionEngineersReport.Replace("Odometer 37092", printed, StringComparison.Ordinal);

        var result = Read(text);
        var reading = Cells(text);

        Assert.Equal(ThirdPartyReportFamily.CollisionEngineers, result.Selection.Family);
        Assert.Equal("Collision Engineers", reading.Assessor);
        Assert.Contains(reading.Assessor!, ThirdPartyReportProfiles.KnownIssuers);
        Assert.Equal("2026-10-07", reading.ReportDate);
        Assert.Equal("roadworthy", reading.Roadworthiness);
        Assert.Equal("repairable", reading.Outcome);
        Assert.Equal(mileage, reading.Mileage);
        Assert.Equal(unit, reading.MileageUnit);
    }

    [Theory]
    [InlineData("online-mot", "Odometer 132000", "\nENGINEER'S COMMENTS\nThe mileage has been calculated from online MOT data.")]
    [InlineData("estimated", "Odometer 37092 Estimated", "")]
    [InlineData("based-on-mot", "Odometer 37092 Based On MOT", "")]
    public void CollisionEngineersMotOrEstimatedFigureStaysEvidenceAndFillsNothing(
        string name,
        string odometer,
        string comments)
    {
        Assert.NotEmpty(name);
        var text = CollisionEngineersReport.Replace("Odometer 37092", odometer, StringComparison.Ordinal) + comments;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Null(Cells(text).Mileage);
    }

    [Theory]
    [InlineData("miles", "Miles 40,881", 40881L, "miles")]
    [InlineData("kms", "Miles 40 881 kms", 40881L, "kilometres")]
    public void AudaglassReportReadsMilesAndOriginalCells(
        string name,
        string printed,
        long mileage,
        string unit)
    {
        Assert.NotEmpty(name);
        var text = AudaglassReport.Replace("Miles 40,881", printed, StringComparison.Ordinal);

        var result = Read(text);
        var reading = Cells(text);

        Assert.Equal(ThirdPartyReportFamily.Audaglass, result.Selection.Family);
        Assert.Equal("Audaglass Engineering Ltd", reading.Assessor);
        Assert.Contains(reading.Assessor!, ThirdPartyReportProfiles.KnownIssuers);
        Assert.Equal("2026-12-02", reading.ReportDate);
        Assert.Equal(mileage, reading.Mileage);
        Assert.Equal(unit, reading.MileageUnit);
    }

    [Theory]
    [InlineData("estimated", "Miles 40,881 Estimated", "")]
    [InlineData("online-mot", "Miles 40,881", "\nThe mileage has been calculated from online MOT data.")]
    public void AudaglassMotOrEstimatedFigureFillsNothing(
        string name,
        string printed,
        string comments)
    {
        Assert.NotEmpty(name);
        var text = AudaglassReport.Replace("Miles 40,881", printed, StringComparison.Ordinal) + comments;

        var row = Row(Read(text), ThirdPartyReportFields.Mileage, string.Empty);

        Assert.Equal(SourceCandidateDisposition.Ambiguous, row!.Disposition);
        Assert.Null(Cells(text).Mileage);
    }

    [Fact]
    public void AudaglassReportWithImageFilenamesDoesNotCollideWithImageEvidence()
    {
        var text = AudaglassReport + "\nName\nDSC09803.JPG\nUploaded On\n27/10/2026 10:56";

        var result = Read(text);

        Assert.Equal(ThirdPartySelectionOutcome.Selected, result.Selection.Outcome);
        Assert.Equal(ThirdPartyReportFamily.Audaglass, result.Selection.Family);
        Assert.Single(result.Selection.Matches);
    }

    [Theory]
    [InlineData("ce-letter", "Please inspect the client's vehicle and email engineers@collisionengineers.co.uk.")]
    [InlineData("estuni", "Estimate Report w/o images\nEstimate Details\nVehicle Details\nMiles 40,881\nGtEstimate Web")]
    [InlineData("authority-note", "Authority Note\nAuthority Details\nClaim Summary\nVehicle Details\nVIN Mileage Colour\nWF05XXGCC5GC70125 40881\nEstimate Summary")]
    public void NonReportDocumentsDoNotMatchTheNewReportSignatures(string name, string text)
    {
        Assert.NotEmpty(name);

        var result = Read(text);

        Assert.Equal(ThirdPartySelectionOutcome.NotApplicable, result.Selection.Outcome);
        Assert.Null(result.Selection.Family);
    }
}
