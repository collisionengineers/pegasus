using Pegasus.Core.Cases;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Cases;

public sealed class CourtPartsOmissionsTests
{
    [Fact]
    public void EveryGridRoundTripsAndTheStartingGridTicksTotalLoss()
    {
        Assert.Equal(7, CourtPartsOmissions.Starting.ToStorage());
        for (var value = 0; value <= 4095; value++)
            Assert.Equal(value, CourtPartsOmissions.FromStorage(value).ToStorage());
        Assert.Throws<ArgumentOutOfRangeException>(() => CourtPartsOmissions.FromStorage(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CourtPartsOmissions.FromStorage(4096));
    }

    [Theory]
    [InlineData(ReportCourtParts.None, false, false)]
    [InlineData(ReportCourtParts.FaoTheCourt, false, false)]
    [InlineData(ReportCourtParts.FaoTheCourt, true, true)]
    [InlineData(ReportCourtParts.StatementPage, false, true)]
    [InlineData(ReportCourtParts.AddendumFeeTerms, false, true)]
    public void ChangesReportDependsOnWhatWouldPrint(ReportCourtParts parts, bool courtLine, bool expected) =>
        Assert.Equal(expected, CourtPartsPolicy.ChangesReport(parts, courtLine));
}
