using Pegasus.Core.Cases;

namespace Pegasus.Core.Reports;

/// <summary>Whether omitting the chosen court parts changes a report's printed content.</summary>
public static class CourtPartsPolicy
{
    public static bool ChangesReport(ReportCourtParts parts, bool addresseeCarriesCourtLine) =>
        (parts & (ReportCourtParts.StatementPage | ReportCourtParts.AddendumFeeTerms)) != 0
        || (parts & ReportCourtParts.FaoTheCourt) != 0 && addresseeCarriesCourtLine;

    public static bool ChangesReport(ReportCourtParts parts, AssessmentReportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var hasLine = snapshot.TypedAddressee
            ? snapshot.ReportFor.Any(IsCourtLine)
            : snapshot.ReportFaoTheCourt || snapshot.FeeNoteFaoTheCourt;
        return ChangesReport(parts, hasLine);
    }

    public static bool IsCourtLine(string line) =>
        string.Equals(line.Trim(), AssessmentReportWording.FaoTheCourt, StringComparison.Ordinal);
}
