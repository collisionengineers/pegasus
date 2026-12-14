using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;
using Pegasus.Web.Presentation;
using BoxLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.OriginalReportBox;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// Our own report on a Case that has its Audit, under the name the Views card
/// gives its work. <paramref name="Snapshot"/> is null until it is generated.
/// </summary>
public sealed record OurOriginalReport(string Name, CaseReportGenerationSnapshot? Snapshot);

/// <summary>One report the box lists; <paramref name="Key"/> is its value in the page address.</summary>
public sealed record OriginalReportChoice(string Key, string Name, bool CouldNotBeRead);

/// <summary>
/// One row of the box. A null <paramref name="Text"/> draws the absent glyph.
/// <paramref name="Editor"/> is set where staff change the value in the row,
/// <paramref name="Value"/> being what its control opens on.
/// <paramref name="Unit"/> is the mileage's unit, chosen beside it.
/// </summary>
public sealed record OriginalReportFigureView(
    string Key,
    string Label,
    string? Text,
    bool IsNumeric,
    AssessmentFieldDefinition? Editor = null,
    string? Value = null,
    OriginalReportFigureView? Unit = null);

/// <summary>
/// The Original report box: the reports it lists and the figures of the one it
/// shows. The third party's reports come in the order they were marked, then
/// ours. Ours shows first once the Audit exists, else the first marked.
/// </summary>
public sealed record OriginalReportBoxView(
    IReadOnlyList<OriginalReportChoice> Reports,
    OriginalReportChoice Shown,
    Guid? OccurrenceId,
    bool IsEditable,
    IReadOnlyList<OriginalReportFigureView> Figures,
    IReadOnlyList<OriginalReportFigureView> More)
{
    /// <summary>The address value that names our own report.</summary>
    public const string OursKey = "ours";

    private static readonly string Miles = CaseOdometer.Format(CaseOdometerUnit.Miles);

    /// <summary>What the mileage's unit reads, in the Vehicle section's own words.</summary>
    public static string UnitWord(string unit) =>
        unit == Miles ? CaseWorkspaceLabels.Vehicle.Miles : CaseWorkspaceLabels.Vehicle.Kilometres;

    /// <summary>The figures after the first rows, in the box's order.</summary>
    private static readonly string[] MorePaths =
    [
        OriginalReportFields.RepairCostExVat,
        OriginalReportFields.Parts,
        OriginalReportFields.Labour,
        OriginalReportFields.PaintAndMaterials,
        OriginalReportFields.Specialist,
        OriginalReportFields.Vat,
        OriginalReportFields.Reserve,
        OriginalReportFields.MinimumRepairDays,
        OriginalReportFields.Guide,
        OriginalReportFields.Retail,
        OriginalReportFields.Trade,
        OriginalReportFields.Mid,
        OriginalReportFields.ValuationAdjustment,
        OriginalReportFields.InspectionDate,
        OriginalReportFields.Reference
    ];

    /// <summary>
    /// The box for a Case, or null when it has no marked report and no Audit.
    /// A report with no values is listed only while editing, where staff fill
    /// it, or when no report has any.
    /// </summary>
    public static OriginalReportBoxView? Of(
        IReadOnlyList<MarkedOriginalReport> marked,
        OurOriginalReport? ours,
        string? chosen,
        bool editing)
    {
        ArgumentNullException.ThrowIfNull(marked);
        if (marked.Count == 0 && ours is null)
        {
            return null;
        }

        var listed = editing || (ours is null && !marked.Any(report => report.HasValues))
            ? marked
            : [.. marked.Where(report => report.HasValues)];
        var names = listed.Select(NameOf).ToArray();
        List<OriginalReportChoice> choices =
        [
            .. listed.Select((report, index) => new OriginalReportChoice(
                report.OccurrenceId.ToString("D"),
                names[index] is { } name && names.Count(other => other == name) == 1 ? name : report.FileName,
                report.CouldNotBeRead))
        ];
        if (ours is not null)
        {
            choices.Add(new(OursKey, ours.Name, CouldNotBeRead: false));
        }

        var shown = choices.Find(choice => string.Equals(choice.Key, chosen, StringComparison.OrdinalIgnoreCase))
            ?? (ours is null ? choices[0] : choices[^1]);
        var report = listed.FirstOrDefault(item => item.OccurrenceId.ToString("D") == shown.Key);
        var editable = editing && report is not null;
        return new(
            choices,
            shown,
            report?.OccurrenceId,
            editable,
            FiguresOf(report, ours, editable),
            MoreOf(report, ours, editable));
    }

    private static string? NameOf(MarkedOriginalReport report) =>
        report.Value(AssessmentVocabulary.OriginalReportAssessor) is { } assessor
        && report.Value(OriginalReportFields.Reference) is { } reference
            ? $"{assessor} · {reference}"
            : null;

    private static List<OriginalReportFigureView> FiguresOf(
        MarkedOriginalReport? report, OurOriginalReport? ours, bool editable)
    {
        var values = report?.Values ?? OurValues(ours?.Snapshot);
        var rows = new List<OriginalReportFigureView>();
        if (report is not null)
        {
            Add(AssessmentVocabulary.OriginalReportAssessor);
        }
        Add(AssessmentVocabulary.OriginalReportDate);
        Add(AssessmentVocabulary.OriginalReportOutcome);
        Add(AssessmentVocabulary.OriginalReportRoadworthiness);
        Add(OriginalReportFields.RepairCostIncVat);
        if (editable || values.ContainsKey(OriginalReportFields.ContractRepair))
        {
            Add(OriginalReportFields.ContractRepair);
        }
        Add(OriginalReportFields.LabourHours);
        Add(OriginalReportFields.LabourRate);
        var engineersValue = Text(values, OriginalReportFields.EngineersValue);
        Add(
            OriginalReportFields.EngineersValue,
            engineersValue is not null && report is null && OurGuide(ours?.Snapshot) is { } guide
                ? $"{engineersValue} ({guide})"
                : engineersValue);
        if (values.GetValueOrDefault(AssessmentVocabulary.OriginalReportOutcome)
            == AssessmentReportOutcomes.Code(AssessmentReportOutcome.TotalLoss))
        {
            Add(OriginalReportFields.SalvageCategory);
            Add(OriginalReportFields.SalvageValue);
            // The settlement of a Total loss: the value less the salvage.
            rows.Add(new(
                "settlement",
                CaseWorkspaceLabels.Settlement.RecommendedSettlement,
                Amount(values, OriginalReportFields.EngineersValue) is { } value
                    && Amount(values, OriginalReportFields.SalvageValue) is { } salvage
                        ? DetailsModel.FormatPounds(value - salvage)
                        : null,
                IsNumeric: true));
        }

        if (report is null)
        {
            // Ours froze its mileage as printed: the figure with its unit.
            rows.Add(new(
                OriginalReportFields.Mileage,
                BoxLabels.Fields[OriginalReportFields.Mileage],
                ours?.Snapshot?.Report.Vehicle.MileageDescription is { } mileage
                    && mileage != AssessmentReportWording.NoMileage
                        ? mileage
                        : null,
                IsNumeric: true));
        }
        else
        {
            // A mileage with no unit of its own reads in miles.
            var unit = values.GetValueOrDefault(OriginalReportFields.MileageUnit, Miles);
            rows.Add(Row(values, OriginalReportFields.Mileage, Text(values, OriginalReportFields.Mileage), editable) with
            {
                Unit = editable
                    ? Row(values, OriginalReportFields.MileageUnit, UnitWord(unit), editable) with { Value = unit }
                    : null
            });
        }

        return rows;

        void Add(string path, string? text = null) =>
            rows.Add(Row(values, path, text ?? Text(values, path), editable));
    }

    private static List<OriginalReportFigureView> MoreOf(
        MarkedOriginalReport? report, OurOriginalReport? ours, bool editable)
    {
        var values = report?.Values ?? OurValues(ours?.Snapshot);
        var rows = new List<OriginalReportFigureView>();
        foreach (var path in MorePaths)
        {
            if (path == OriginalReportFields.ValuationAdjustment)
            {
                rows.AddRange((report?.Adjustments ?? []).Select((adjustment, index) => new OriginalReportFigureView(
                    string.Create(CultureInfo.InvariantCulture, $"{path}.{index}"),
                    adjustment.Label ?? string.Empty,
                    DetailsModel.DisplayAssessmentValue(OriginalReportFields.Definitions[path].Definition, adjustment.Amount),
                    IsNumeric: true)));
                continue;
            }

            var text = path == OriginalReportFields.MinimumRepairDays ? RepairDays(values) : Text(values, path);
            if (text is not null || (editable && OriginalReportFields.Definitions[path].IsEditable))
            {
                rows.Add(Row(values, path, text, editable));
            }
        }

        return rows;
    }

    private static OriginalReportFigureView Row(
        IReadOnlyDictionary<string, string> values, string path, string? text, bool editable)
    {
        var field = OriginalReportFields.Definitions[path];
        return new(
            path,
            BoxLabels.Fields[path],
            text,
            field.Definition.Type is AssessmentFieldType.Money or AssessmentFieldType.Number
                or AssessmentFieldType.WholeNumber,
            editable && field.IsEditable ? field.Definition : null,
            values.GetValueOrDefault(path));
    }

    private static string? Text(IReadOnlyDictionary<string, string> values, string path)
    {
        if (values.GetValueOrDefault(path) is not { } value)
        {
            return null;
        }

        return path == OriginalReportFields.Mileage && long.TryParse(
            value, NumberStyles.None, CultureInfo.InvariantCulture, out var mileage)
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{mileage:N0} {values.GetValueOrDefault(OriginalReportFields.MileageUnit, Miles)}")
                : DetailsModel.DisplayAssessmentValue(OriginalReportFields.Definitions[path].Definition, value);
    }

    private static string? RepairDays(IReadOnlyDictionary<string, string> values)
    {
        var minimum = values.GetValueOrDefault(OriginalReportFields.MinimumRepairDays);
        var maximum = values.GetValueOrDefault(OriginalReportFields.MaximumRepairDays);
        return minimum is null && maximum is null
            ? null
            : minimum is null || maximum is null || minimum == maximum
                ? $"{minimum ?? maximum} {BoxLabels.Days}"
                : $"{minimum}–{maximum} {BoxLabels.Days}";
    }

    private static decimal? Amount(IReadOnlyDictionary<string, string> values, string path) =>
        decimal.TryParse(
            values.GetValueOrDefault(path), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            ? amount
            : null;

    /// <summary>
    /// Our report's printed figures, from its frozen snapshot, under the paths
    /// a marked report keeps its own.
    /// </summary>
    private static Dictionary<string, string> OurValues(CaseReportGenerationSnapshot? snapshot)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (snapshot is null)
        {
            return values;
        }

        var report = snapshot.Report;
        var printed = snapshot.Costs.Printed;
        Date(AssessmentVocabulary.OriginalReportDate, report.ReportDate);
        Text(AssessmentVocabulary.OriginalReportOutcome, AssessmentReportOutcomes.Code(report.Outcome));
        Text(AssessmentVocabulary.OriginalReportRoadworthiness, report.LegalStatus);
        Figure(OriginalReportFields.RepairCostIncVat, printed.Gross);
        Figure(OriginalReportFields.LabourHours, snapshot.Costs.TotalLabourHours, "0.##");
        Figure(OriginalReportFields.LabourRate, snapshot.Costs.HourlyRate);
        Figure(OriginalReportFields.EngineersValue, snapshot.EngineerValue);
        Text(OriginalReportFields.SalvageCategory, report.SalvageCategory);
        Figure(OriginalReportFields.SalvageValue, report.SalvageValue);
        Figure(OriginalReportFields.RepairCostExVat, printed.Net);
        Figure(OriginalReportFields.Parts, printed.Parts);
        Figure(OriginalReportFields.Labour, printed.Labour);
        Figure(OriginalReportFields.PaintAndMaterials, printed.Materials);
        Figure(OriginalReportFields.Specialist, printed.Specialist);
        Figure(OriginalReportFields.Vat, printed.Vat);
        // A report with no retail figure froze it as nothing.
        Figure(OriginalReportFields.Retail, report.RetailValue == 0 ? null : report.RetailValue);
        Figure(OriginalReportFields.Trade, report.TradeValue);
        Date(OriginalReportFields.InspectionDate, report.Assessed);
        return values;

        void Figure(string path, decimal? value, string format = "0.00") =>
            Text(path, value?.ToString(format, CultureInfo.InvariantCulture));
        void Date(string path, DateOnly value) =>
            Text(path, value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        void Text(string path, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[path] = value;
            }
        }
    }

    /// <summary>
    /// The guide our Engineer's Value came from, as the snapshot froze it. A
    /// typed value names no calculation and gets none. A snapshot frozen before
    /// the guide was kept names it only when it was taken from a single guide.
    /// </summary>
    private static string? OurGuide(CaseReportGenerationSnapshot? snapshot)
    {
        if (snapshot?.AppliedValuationId is null)
        {
            return null;
        }

        var source = snapshot.EngineerValueGuide
            ?? (snapshot.Guides.ValuationGuides.Count == 1 ? snapshot.Guides.ValuationGuides[0] : null);
        return source is { } named ? CaseWorkspaceLabels.Valuation.SourceLabel(named) : null;
    }
}
