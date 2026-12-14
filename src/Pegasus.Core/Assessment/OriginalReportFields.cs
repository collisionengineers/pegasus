using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Assessment;

/// <summary>
/// One value the Original report box shows of a marked report, with the
/// definition its values are checked against. <paramref name="IsEditable"/> is
/// false for a value the box only shows as the report printed it.
/// </summary>
public sealed record OriginalReportField(AssessmentFieldDefinition Definition, bool IsEditable = true)
{
    public string Path => Definition.Path;
}

/// <summary>
/// One figure read from a marked report. <paramref name="Position"/> is 0 but
/// for the printed valuation adjustments, which a report may print more than
/// one of: they count from 0 in print order, each with the
/// <paramref name="Label"/> the report printed beside it.
/// </summary>
public sealed record OriginalReportFigure(string Path, int Position, string Value, string? Label = null);

/// <summary>
/// How Pegasus's reading of a marked report ended. A report with no state has
/// not been read, or its last reading failed for a reason that may pass.
/// </summary>
public enum OriginalReportReadState
{
    /// <summary>Its figures were read and recorded.</summary>
    Read,

    /// <summary>It is not a report whose printing Pegasus can read.</summary>
    NotRecognised,

    /// <summary>It is a scan whose text has not arrived yet.</summary>
    AwaitingOcr,

    /// <summary>The file could not be opened as a document.</summary>
    Unreadable
}

/// <summary>
/// How reading one report ended, and what it printed. A null
/// <paramref name="State"/> says the reading failed for a reason that may
/// pass, so the report is still to be read. <paramref name="Reading"/> is null
/// unless something was read from it.
/// </summary>
public sealed record OriginalReportRead(OriginalReportReadState? State, OriginalReportReading? Reading = null)
{
    /// <summary>The reading failed for now; nothing is known of the report.</summary>
    public static OriginalReportRead FailedForNow { get; } = new(State: null);

    /// <summary>This read, or <see cref="FailedForNow"/> when it read any other bytes than the file's.</summary>
    public OriginalReportRead ForBytes(string sha256) =>
        Reading is null || string.Equals(Reading.Sha256, sha256, StringComparison.OrdinalIgnoreCase)
            ? this
            : FailedForNow;
}

/// <summary>
/// The values kept for each report marked as an original report: the four
/// Original report details and the report's printed figures. They belong to the
/// report, not to the Case's own assessment, so they are not part of
/// <see cref="AssessmentVocabulary"/>; the four details, which a standalone
/// Audit also keeps as assessment fields, use that vocabulary's definitions.
/// </summary>
public static class OriginalReportFields
{
    public const string RepairCostIncVat = "original_report.repair_cost_inc_vat";
    public const string ContractRepair = "original_report.contract_repair";
    public const string LabourHours = "original_report.labour_hours";
    public const string LabourRate = "original_report.labour_rate";
    public const string EngineersValue = "original_report.engineers_value";
    public const string SalvageCategory = "original_report.salvage_category";
    public const string SalvageValue = "original_report.salvage_value";
    public const string Mileage = "original_report.mileage";
    public const string MileageUnit = "original_report.mileage_unit";
    public const string RepairCostExVat = "original_report.repair_cost_ex_vat";
    public const string Parts = "original_report.parts";
    public const string Labour = "original_report.labour";
    public const string PaintAndMaterials = "original_report.paint_and_materials";
    public const string Specialist = "original_report.specialist";
    public const string Vat = "original_report.vat";
    public const string Reserve = "original_report.reserve";
    public const string MinimumRepairDays = "original_report.repair_days_minimum";
    public const string MaximumRepairDays = "original_report.repair_days_maximum";
    public const string Guide = "original_report.guide";
    public const string Retail = "original_report.retail";
    public const string Trade = "original_report.trade";
    public const string Mid = "original_report.mid";
    public const string ValuationAdjustment = "original_report.valuation_adjustment";
    public const string InspectionDate = "original_report.inspection_date";
    public const string Reference = "original_report.reference";

    /// <summary>The longest label kept beside a printed valuation adjustment.</summary>
    public const int MaximumLabelLength = 100;

    private static readonly OriginalReportField[] FieldList =
    [
        new(AssessmentVocabulary.Definitions[AssessmentVocabulary.OriginalReportAssessor]),
        new(AssessmentVocabulary.Definitions[AssessmentVocabulary.OriginalReportDate]),
        new(AssessmentVocabulary.Definitions[AssessmentVocabulary.OriginalReportOutcome]),
        new(AssessmentVocabulary.Definitions[AssessmentVocabulary.OriginalReportRoadworthiness]),
        new(new(RepairCostIncVat, AssessmentFieldType.Money, 20)),
        new(new(ContractRepair, AssessmentFieldType.Money, 20)),
        new(new(LabourHours, AssessmentFieldType.Number, 20)),
        new(new(LabourRate, AssessmentFieldType.Money, 20)),
        new(new(EngineersValue, AssessmentFieldType.Money, 20)),
        new(new(SalvageCategory, AssessmentFieldType.Enumerated, 5, Codes: ["A", "B", "S", "N"])),
        new(new(SalvageValue, AssessmentFieldType.Money, 20)),
        new(new(Mileage, AssessmentFieldType.WholeNumber, 10)),
        new(new(MileageUnit, AssessmentFieldType.Enumerated, 20,
            Codes: [CaseOdometer.Format(CaseOdometerUnit.Miles), CaseOdometer.Format(CaseOdometerUnit.Kilometres)])),
        new(new(RepairCostExVat, AssessmentFieldType.Money, 20)),
        new(new(Parts, AssessmentFieldType.Money, 20)),
        new(new(Labour, AssessmentFieldType.Money, 20)),
        new(new(PaintAndMaterials, AssessmentFieldType.Money, 20)),
        new(new(Specialist, AssessmentFieldType.Money, 20)),
        new(new(Vat, AssessmentFieldType.Money, 20)),
        new(new(Reserve, AssessmentFieldType.Money, 20)),
        new(new(MinimumRepairDays, AssessmentFieldType.WholeNumber, 10), IsEditable: false),
        new(new(MaximumRepairDays, AssessmentFieldType.WholeNumber, 10), IsEditable: false),
        new(new(Guide, AssessmentFieldType.Text, 100), IsEditable: false),
        new(new(Retail, AssessmentFieldType.Money, 20)),
        new(new(Trade, AssessmentFieldType.Money, 20)),
        new(new(Mid, AssessmentFieldType.Money, 20)),
        new(new(ValuationAdjustment, AssessmentFieldType.Money, 20), IsEditable: false),
        new(new(InspectionDate, AssessmentFieldType.Date, 10)),
        new(new(Reference, AssessmentFieldType.Text, 200)),
    ];

    /// <summary>Every value a marked report may hold, keyed by path.</summary>
    public static IReadOnlyDictionary<string, OriginalReportField> Definitions { get; } =
        FieldList.ToDictionary(field => field.Path, StringComparer.Ordinal);

    /// <summary>
    /// The figures one report printed, each in its field's canonical form. The
    /// four details are the reading's own
    /// (<see cref="OriginalReportPrefillPolicy.Writes"/>). A figure the report
    /// did not print, printed twice differently, or printed as something its
    /// field cannot hold is absent: it is never guessed. The costs are the
    /// agreed ones, or the assessed ones when the report agrees none; never a
    /// supplement, an initial estimate or a contract repair sum, which has a
    /// figure of its own. Beside a contract repair, costs printed as £0.00
    /// because the whole job is that sum are absent too. The value is the final
    /// one, or the pre-accident value when the report prints no final one.
    /// </summary>
    public static IReadOnlyList<OriginalReportFigure> Figures(
        ThirdPartyReportExtractionResult extraction,
        OriginalReportReading reading)
    {
        ArgumentNullException.ThrowIfNull(extraction);
        ArgumentNullException.ThrowIfNull(reading);
        if (extraction.Candidate is not { } candidate)
        {
            return [];
        }

        var figures = new List<OriginalReportFigure>();
        var costs = Costs(ThirdPartyEstimateRole.Agreed) ?? Costs(ThirdPartyEstimateRole.Assessed);
        // A contract repair printed as £0.00 is none.
        var contractRepair = Costs(ThirdPartyEstimateRole.ContractRepair)?.Net;
        var isContractRepair = contractRepair?.Value is > 0m;
        var zeroCostsAreBlank = isContractRepair
            && costs is not null
            && ThirdPartyReportValidation.PrintsZeroTotals(costs);
        AddCost(RepairCostIncVat, costs?.Gross);
        if (isContractRepair)
        {
            AddNumber(ContractRepair, contractRepair);
        }
        AddNumber(LabourHours, costs?.LabourHours);
        AddCost(LabourRate, costs?.LabourRate);
        AddCost(RepairCostExVat, costs?.Net);
        AddCost(Parts, costs?.Parts);
        AddCost(Labour, costs?.LabourAmount);
        AddCost(PaintAndMaterials, costs?.PaintMaterials);
        AddCost(Specialist, costs?.SpecialistCharges);
        AddCost(Vat, costs?.VatAmount);

        // A final value printed twice differently is still the report's final
        // value, so the pre-accident value does not stand in for it.
        AddNumber(EngineersValue, candidate.Valuation.FinalValue is
            { Source.Disposition: not SourceCandidateDisposition.Missing } final
                ? final
                : candidate.Valuation.PreAccidentValue);
        Add(SalvageCategory, candidate.Valuation.SalvageCategory?.Value);
        AddNumber(SalvageValue, candidate.Valuation.SalvageValue);
        Add(Mileage, reading.Mileage?.ToString(CultureInfo.InvariantCulture));
        Add(MileageUnit, reading.MileageUnit);
        AddNumber(Reserve, candidate.Valuation.Reserve);
        AddNumber(MinimumRepairDays, candidate.Declaration.MinimumRepairDays);
        AddNumber(MaximumRepairDays, candidate.Declaration.MaximumRepairDays);
        Add(Guide, candidate.Valuation.Guide?.Value);
        AddNumber(Retail, candidate.Valuation.Retail);
        AddNumber(Trade, candidate.Valuation.Trade);
        AddNumber(Mid, candidate.Valuation.Mid);
        Add(InspectionDate, candidate.Parties.InspectionDate?.Value?
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Add(Reference, candidate.Identity.ReportReference?.Value);

        // The adjustments have no typed slot on the candidate: they are the
        // report's own rows, in the order it printed them.
        var position = 0;
        foreach (var row in extraction.Candidates)
        {
            if (row is { Field: ThirdPartyReportFields.ValuationAdjustment, Disposition: SourceCandidateDisposition.Usable }
                && Canonical(ValuationAdjustment, row.NormalizedValue) is { } amount)
            {
                figures.Add(new(ValuationAdjustment, position++, amount, PrintedLabel(row.RawValue)));
            }
        }

        return figures;

        ThirdPartyReportEstimate? Costs(ThirdPartyEstimateRole role) =>
            candidate.Estimates.SingleOrDefault(estimate => estimate.Role == role);

        void AddCost(string path, ThirdPartyReportFact<decimal?>? fact)
        {
            if (!zeroCostsAreBlank || fact?.Value is not 0m)
            {
                AddNumber(path, fact);
            }
        }

        void AddNumber(string path, ThirdPartyReportFact<decimal?>? fact) =>
            Add(path, fact?.Value?.ToString(CultureInfo.InvariantCulture));

        void Add(string path, string? value)
        {
            if (Canonical(path, value) is { } canonical)
            {
                figures.Add(new(path, 0, canonical));
            }
        }
    }

    // The field owns the canonical form; a value it refuses is not a figure.
    private static string? Canonical(string path, string? value)
    {
        try
        {
            return AssessmentPolicy.NormalizeValue(Definitions[path].Definition, value);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // The row keeps the whole printed line, "Urban edition adjustment 11,120";
    // its label is the line without the amount that ends it.
    private static string? PrintedLabel(string? printedLine)
    {
        var label = printedLine?.TrimEnd("0123456789,. ".ToCharArray());
        return string.IsNullOrEmpty(label) ? null
            : label.Length <= MaximumLabelLength ? label
            : label[..MaximumLabelLength];
    }
}
