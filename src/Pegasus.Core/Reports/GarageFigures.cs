using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using static Pegasus.Core.Reports.AssessmentReportWording;

namespace Pegasus.Core.Reports;

/// <summary>One part on the garage figures: a blank <see cref="Amount"/> is a part with no price.</summary>
public sealed record GarageFiguresPart(int Quantity, string Description, decimal? Amount);

/// <summary>
/// What the garage figures print: the parts and the repair cost of one
/// generated report, for the garage. Every figure is the report's own, read
/// from the specification its generation froze, so the document agrees with
/// the report whatever has changed on the Case since. Only
/// <see cref="Garage"/> is the Case's Repairer as it stands when printed.
/// </summary>
public sealed record GarageFiguresSnapshot(
    AssessmentReportSnapshot Report,
    string? Garage,
    IReadOnlyList<GarageFiguresPart> Parts,
    decimal PartsDiscount)
{
    public const string TemplateVersion = "garage-figures-v1";

    public const string Title = "GARAGE FIGURES";
    public const string GarageLabel = "Garage:";
    public const string QuantityHeading = "Qty";
    public const string PartsHeading = "Parts";
    public const string PartsDiscountLabel = "Parts Discount";
    public const string TotalPartsLabel = "Total Parts";

    /// <summary>What staff are told when the document cannot be made.</summary>
    public const string NotGenerated = "The garage figures could not be generated.";

    /// <summary>
    /// The garage figures of a generation. Refused when the parts listed, less
    /// their discount, are not the Parts figure the report printed.
    /// </summary>
    public static GarageFiguresSnapshot For(CaseReportGenerationSnapshot generation, string? garage)
    {
        ArgumentNullException.ThrowIfNull(generation);
        var estimate = generation.CurrentEstimate;
        var parts = estimate.Lines
            .Where(line => EstimateOperations.FromLineType(line.Type) == EstimateOperation.Replace)
            .OrderBy(line => line.Position)
            .Select(line =>
            {
                var quantity = line.Quantity is > 0 ? line.Quantity.Value : 1;
                return new GarageFiguresPart(
                    quantity,
                    !string.IsNullOrWhiteSpace(line.Description)
                        ? line.Description.Trim()
                        : line.GuideCode?.Trim() ?? string.Empty,
                    line.Price is { } price && price != 0m ? price * quantity : null);
            })
            .ToArray();
        var breakdown = EstimateTotals.Breakdown(estimate);
        var listed = decimal.Round(parts.Sum(part => part.Amount ?? 0m), 2, MidpointRounding.AwayFromZero);
        if (listed != breakdown.Parts
            || breakdown.Parts - breakdown.PartsDiscount != generation.Report.Costs.Printed.Parts)
        {
            throw new ReportRenderRejectedException(NotGenerated);
        }
        return new(
            generation.Report,
            string.IsNullOrWhiteSpace(garage) ? null : garage.Trim(),
            parts,
            breakdown.PartsDiscount);
    }

    /// <summary>Date and Our Ref, as the report prints them.</summary>
    public IReadOnlyList<ReportRow> References => [.. AssessmentReportWording.References(Report).Take(2)];

    /// <summary>Make, Registration, Model and VIN: the first four of the report's Vehicle Details.</summary>
    public IReadOnlyList<ReportRow> Vehicle => [.. VehicleDetails(Report).Take(4)];

    /// <summary>The sums under the parts: the discount when there is one, then the report's Parts figure.</summary>
    public IReadOnlyList<ReportCostRow> PartsSums
    {
        get
        {
            var total = new ReportCostRow(TotalPartsLabel, Money(Report.Costs.Printed.Parts), ReportCostRowKind.Total);
            return PartsDiscount == 0m
                ? [total]
                : [new(PartsDiscountLabel, Money(-PartsDiscount), ReportCostRowKind.Subtotal), total];
        }
    }
}

/// <summary>The garage figures as drawn, and the frozen specification they were drawn from.</summary>
public sealed record PrintedGarageFigures(RenderedReportArtifact Artifact, Guid EstimateId, int EstimateVersion);

/// <summary>
/// Prints the garage figures of a report that has been generated. Nothing is
/// kept or changed: it takes no edit lease and works in any state of the Case,
/// on a stale report too, which prints the figures that report printed.
/// </summary>
public sealed class PrintGarageFigures(
    ICaseReportGenerationStore generations,
    ICaseDataQueries caseData,
    IEstimateDocumentRenderer renderer)
{
    /// <summary>
    /// The figures of the generation named, or of the work's current one when
    /// none is. Null when there is no such generation or its report has no
    /// file yet; a <see cref="ReportRenderRejectedException"/> when the
    /// document cannot be made.
    /// </summary>
    public async Task<PrintedGarageFigures?> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid? generationId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var generation = generationId is { } id
            ? await generations.GetAsync(actor, caseId, id, cancellationToken).ConfigureAwait(false)
            : await generations.GetCurrentAsync(actor, caseId, work, cancellationToken).ConfigureAwait(false);
        if (generation is null || !generation.Artifacts.Any(artifact =>
            artifact is
            {
                Kind: CaseReportArtifactKind.AssessmentReport,
                Filing: CaseReportArtifactFiling.Stored or CaseReportArtifactFiling.BeingStored,
            }))
        {
            return null;
        }

        var data = await caseData.GetAsync(caseId, work, cancellationToken).ConfigureAwait(false);
        var snapshot = GarageFiguresSnapshot.For(
            generation.Snapshot, data?.Inspection.RepairerName?.Current?.Value);
        var artifact = await renderer.RenderAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return new(artifact, generation.Snapshot.CurrentEstimateId, generation.Snapshot.CurrentEstimateVersion);
    }
}
