using Pegasus.Core.Intake.ThirdPartyReports;
using System.Globalization;

namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

public sealed partial class ThirdPartyReportExtractionTests
{
    [Fact]
    public void VmgEngineerReportSuppliesItsPrintedFiguresAndIdentity()
    {
        var result = Read(VmgPack.EngineerReport);
        var reading = Cells(VmgPack.EngineerReport);
        Assert.Equal(ThirdPartyReportFamily.Audaglass, result.Selection.Family);
        Assert.Equal("audaglass/1", Assert.Single(result.Selection.Matches).SignatureKey);
        Assert.Equal("2026-12-02", reading.ReportDate);
        Assert.Equal(40881L, reading.Mileage);
        Assert.Equal("miles", reading.MileageUnit);
        Assert.Null(reading.Outcome);
        Assert.Equal("WF0AXXGCDA1A23456", Value(result, ThirdPartyReportFields.Vin, string.Empty));
        Assert.Equal("Example Engineer", Value(result, ThirdPartyReportFields.EngineerName, string.Empty));
        Assert.Equal("VMG-100001", Value(result, ThirdPartyReportFields.ClaimReference, "your-ref"));
        Assert.Equal("CLM3000001", Value(result, ThirdPartyReportFields.ReportReference, "our-ref"));
        Assert.Equal(15170m, decimal.Parse(Value(result, ThirdPartyReportFields.PreAccidentValue, string.Empty)!, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("engineer", true)]
    [InlineData("estimate", false)]
    [InlineData("authority", false)]
    [InlineData("invoice", false)]
    [InlineData("fee-invoice", false)]
    [InlineData("photos", false)]
    public void OnlyTheVmgEngineerReportHasAReportSignature(string kind, bool expected)
    {
        var text = kind switch
        {
            "engineer" => VmgPack.EngineerReport,
            "estimate" => VmgPack.Estimate,
            "authority" => VmgPack.Authority,
            "invoice" => VmgPack.Invoice,
            "fee-invoice" => VmgPack.FeeInvoice,
            "photos" => VmgPack.PhotoReport,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        Assert.Equal(expected, ThirdPartyReportProfiles.IsRecognisedReport(ThirdPartySourcePage.Read(Readable(text))));
    }
}
