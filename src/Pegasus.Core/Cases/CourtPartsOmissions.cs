using Pegasus.Core.Reports;

namespace Pegasus.Core.Cases;

[Flags]
public enum ReportCourtParts
{
    None = 0,
    FaoTheCourt = 1,
    StatementPage = 2,
    AddendumFeeTerms = 4
}

/// <summary>The Principal's omitted parts for each primary report outcome.</summary>
public sealed record CourtPartsOmissions(
    ReportCourtParts TotalLoss,
    ReportCourtParts Repairable,
    ReportCourtParts CashInLieu,
    ReportCourtParts ContractRepair)
{
    public static CourtPartsOmissions Starting { get; } = new(
        ReportCourtParts.FaoTheCourt | ReportCourtParts.StatementPage | ReportCourtParts.AddendumFeeTerms,
        ReportCourtParts.None, ReportCourtParts.None, ReportCourtParts.None);

    public ReportCourtParts For(AssessmentReportOutcome outcome) => outcome switch
    {
        AssessmentReportOutcome.TotalLoss => TotalLoss,
        AssessmentReportOutcome.Repairable => Repairable,
        AssessmentReportOutcome.CashInLieu => CashInLieu,
        AssessmentReportOutcome.ContractRepair => ContractRepair,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    public int ToStorage()
    {
        var values = (int)TotalLoss | ((int)Repairable << 3) | ((int)CashInLieu << 6) | ((int)ContractRepair << 9);
        if (((int)TotalLoss & ~7) != 0 || ((int)Repairable & ~7) != 0
            || ((int)CashInLieu & ~7) != 0 || ((int)ContractRepair & ~7) != 0)
            throw new InvalidOperationException("Court parts contain an invalid flag.");
        return values;
    }

    public static CourtPartsOmissions FromStorage(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 4095);
        return new((ReportCourtParts)(value & 7), (ReportCourtParts)((value >> 3) & 7),
            (ReportCourtParts)((value >> 6) & 7), (ReportCourtParts)((value >> 9) & 7));
    }
}
