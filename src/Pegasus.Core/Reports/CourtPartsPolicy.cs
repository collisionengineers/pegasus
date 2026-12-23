using Pegasus.Core.Cases;

namespace Pegasus.Core.Reports;

/// <summary>Whether a choice of court parts to leave out changes what a report prints.</summary>
public static class CourtPartsPolicy
{
    public static bool ChangesReport(ReportCourtParts parts, bool addresseeCarriesCourtLine) =>
        (parts & (ReportCourtParts.StatementPage | ReportCourtParts.AddendumFeeTerms)) != 0
        || (parts & ReportCourtParts.FaoTheCourt) != 0 && addresseeCarriesCourtLine;

    /// <summary>
    /// Whether <paramref name="snapshot"/>'s report would print something else
    /// if it left out <paramref name="omitted"/>: a part it printed goes, or
    /// one it left out comes back.
    /// </summary>
    public static bool ChangesReport(AssessmentReportSnapshot snapshot, ReportCourtParts omitted)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var hasLine = snapshot.TypedAddressee
            ? snapshot.ReportFor.Any(IsCourtLine)
            : snapshot.ReportFaoTheCourt || snapshot.FeeNoteFaoTheCourt;
        return ChangesReport(snapshot.OmittedCourtParts ^ omitted, hasLine);
    }

    public static bool IsCourtLine(string line) =>
        string.Equals(line.Trim(), AssessmentReportWording.FaoTheCourt, StringComparison.Ordinal);
}
