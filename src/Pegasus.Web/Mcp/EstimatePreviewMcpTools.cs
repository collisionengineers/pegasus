using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;

namespace Pegasus.Web.Mcp;

internal sealed record EstimatePreviewSelector(
    [property: Description("The repair spec identifier from pegasus_estimate_list.")] Guid EstimateId,
    [property: Description("A snapshot identifier from pegasus_estimate_get; omit for the live spec.")] Guid? SnapshotId = null);

internal sealed record EstimatePreviewToolResult(
    Guid CaseId,
    string Work,
    string Action,
    EstimateScalingToolItem? Scaling,
    EstimateComparisonToolItem? Comparison,
    string CorrelationId);

internal sealed record EstimateScalingToolItem(
    EstimateDetailsToolItem Details, IReadOnlyList<EstimateLineInput> Lines,
    decimal Factor, decimal PriceFactor, decimal GrossBefore, EstimateTotalsToolItem Totals,
    bool LabourAtFloor, decimal GrossAfter);

internal sealed record EstimateLineChangeToolItem(
    EstimateLineToolItem From, EstimateLineToolItem To, IReadOnlyList<string> ChangedFields);

internal sealed record EstimateComparisonToolItem(
    IReadOnlyList<EstimateLineToolItem> Added, IReadOnlyList<EstimateLineChangeToolItem> Changed,
    IReadOnlyList<EstimateLineToolItem> Removed, decimal GrossFrom, decimal GrossTo,
    IReadOnlyList<EstimateLineChangeToolItem> Unchanged, decimal RateFrom, decimal RateTo, decimal GrossDelta);

internal sealed record EstimateDocumentPreviewToolResult(
    Guid CaseId, string Work, Guid EstimateId, int Version, string FileName,
    long ContentLength, string Sha256, bool ContentIncluded, string? Notice, string CorrelationId);

[McpServerToolType]
internal sealed class EstimatePreviewMcpTools(
    IGetCaseHeader getCaseHeader,
    IListCaseEstimates estimates,
    IGetCaseAssessment assessment,
    IRepairSpecificationSnapshotStore snapshots,
    IRenderCaseEstimateDocument renderDocument,
    PrintGarageFigures printGarageFigures,
    IEstimateDocumentPresentationStore presentations,
    LabourRateCardAdministration rateCards,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor)
{
    private static readonly JsonSerializerOptions PreviewJson = new(JsonSerializerDefaults.Web);

    [McpServerTool(
        Name = "pegasus_estimate_preview",
        Title = "Preview repair spec",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Preview scaling for a Repair spec, compare two versions, open its Estimate document as Print Repair Spec does, or open the garage figures of the work's generated report as Garage figures does.")]
    public Task<CallToolResult> PreviewAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("scale, compare, document or garage_figures.")] string action,
        [Description("The estimate and optional snapshot to scale or compare; document takes the live estimate only. Required except for garage_figures, which prints the current report and takes none.")] EstimatePreviewSelector? fromVersion = null,
        [Description("compare: the second estimate and optional snapshot.")] EstimatePreviewSelector? toVersion = null,
        [Description("scale: the target percentage of the Engineer's Value.")] decimal? targetPercentOfValue = null,
        [Description("scale: the labour rate floor in pounds per hour; omit for the default.")] decimal? floorLabourRate = null,
        [Description("scale: the price floor as a percentage; omit for the default.")] decimal? floorPricePercent = null,
        [Description("scale: the proposed ordered lines; omit to use the selected version.")] IReadOnlyList<EstimateLineToolInput>? lines = null,
        [Description("scale: the proposed hourly labour rate before regional uplift.")] decimal? labourRate = null,
        [Description("scale: the selected labour-rate card identifier from pegasus_estimate_list.rateCards[].id.")] Guid? rateCardId = null,
        [Description("scale: the selected labour-rate card version from pegasus_estimate_list.rateCards[].version.")] long? rateCardVersion = null,
        [Description("scale: the proposed other costs.")] decimal? otherCosts = null,
        [Description("scale: the proposed VAT percentage.")] decimal? vatPercent = null,
        [Description("scale: Registered or NotRegistered.")] string? repairerVatStatus = null,
        [Description("scale: VAT categories Labour, Parts, Materials or Specialist.")] IReadOnlyList<string>? vatCategories = null,
        [Description("scale: the proposed discounts.")] EstimateDiscountsToolInput? discounts = null,
        [Description("scale: whether regional labour uplift applies.")] bool? regionalUplift = null,
        [Description("document and garage_figures: byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        [Description("For a PDF only, the first page to return (1-based); omit to start at page 1.")] int? fromPage = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return auditor.CallAsync("pegasus_estimate_preview", AutomationMcpAuditor.Resource(caseId), async context =>
        {
            AutomationMcpErrors.RequireId(caseId, "case identifier");
            if ((action is "scale" or "document") && toVersion is not null)
                throw new McpException("For scale or document, omit toVersion.");
            if (action == "document" && fromVersion?.SnapshotId is not null)
                throw new McpException("For document, omit snapshotId.");
            if ((action is "document" or "garage_figures") && fromPage is < 1)
                throw new McpException("fromPage must be 1 or greater.");
            var (selector, workName) = await AutomationCaseWork.ReadWorkAsync(getCaseHeader, caseId, context.Actor, work, cancellationToken);
            if (action == "garage_figures")
            {
                if (fromVersion is not null || toVersion is not null)
                    throw new McpException("For garage_figures, omit fromVersion and toVersion.");
                var limit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
                PrintedGarageFigures? printed;
                try
                {
                    printed = await printGarageFigures.ExecuteAsync(caseId, selector, null, context.Actor, cancellationToken);
                }
                catch (ReportRenderRejectedException)
                {
                    throw new McpException(GarageFiguresSnapshot.NotGenerated);
                }
                if (printed is null)
                    throw new McpException("The work has no generated report; generate the report first.");
                return await DeliverAsync(context, caseId, workName, printed.Artifact, printed.EstimateId, printed.EstimateVersion,
                    garageFigures: true, limit, fromPage, cancellationToken);
            }
            if (fromVersion is null)
                throw new McpException("For scale, compare or document, give fromVersion.");
            var first = await ResolveAsync(caseId, selector, fromVersion, cancellationToken);
            if (action == "scale")
            {
                if (targetPercentOfValue is not { } target)
                    throw new McpException("Scaling needs targetPercentOfValue.");
                var details = AssessmentMcpTools.EditedDetails(first.Details, first.Details.Name, labourRate,
                    otherCosts, vatPercent, repairerVatStatus, vatCategories, discounts, regionalUplift, rateCardId is not null);
                if (rateCardId is { } selectedCard)
                {
                    var card = (await rateCards.ListAsync(context.Actor, cancellationToken)).SingleOrDefault(item => item.Id == selectedCard);
                    details = EstimatePolicy.SelectEditorRate(details, selectedCard, rateCardVersion, card);
                }
                else if (rateCardVersion is not null)
                    throw new ArgumentException("Select a labour-rate card for the specified version.");
                if (lines is not null)
                    first = EstimatePolicy.Edited(caseId, context.Actor, first, details,
                        lines.Select(AssessmentMcpTools.MapLineInput).ToArray(), lines.Select(line => line.LineId).ToArray(), timeProvider.GetUtcNow(), context.EstimateRoute);
                else first = first with { Details = EstimatePolicy.RetainEditorRate(EstimatePolicy.ValidateDetails(details), first.Details) };
                var projection = await assessment.ExecuteAsync(caseId, selector, cancellationToken);
                var field = projection?.Field(AssessmentVocabulary.ValueEngineer);
                decimal? value = field is not null && decimal.TryParse(field.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed : null;
                var gross = RepairSpecificationScaling.TargetGross(value, target);
                var defaults = ScalingFloors.Default;
                var result = RepairSpecificationScaling.Scale(first, gross,
                    new(floorLabourRate ?? defaults.LabourRatePerHour, floorPricePercent ?? defaults.PricePercent));
                var mapped = new EstimateScalingToolItem(AssessmentMcpTools.MapDetails(result.Details), result.Lines,
                    result.Factor, result.PriceFactor, result.GrossBefore, AssessmentMcpTools.MapTotals(result.Totals),
                    result.LabourAtFloor, result.GrossAfter);
                return PreviewResult(new EstimatePreviewToolResult(caseId, workName, action, mapped, null, context.TraceIdentifier));
            }
            if (action == "compare")
            {
                if (toVersion is null) throw new McpException("Comparing needs toVersion.");
                var second = await ResolveAsync(caseId, selector, toVersion, cancellationToken);
                var difference = fromVersion == toVersion ? null : RepairSpecificationComparison.Compare(first, second);
                return PreviewResult(new EstimatePreviewToolResult(caseId, workName, action, null,
                    difference is null ? null : MapComparison(difference), context.TraceIdentifier));
            }
            if (action == "document")
            {
                var limit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
                var rendered = await renderDocument.ExecuteAsync(caseId, fromVersion.EstimateId, context.Actor, selector, cancellationToken);
                if (rendered.Outcome == RenderCaseEstimateDocumentOutcome.NotFound)
                    throw new McpException("The estimate was not found on this case.");
                if (rendered.Outcome == RenderCaseEstimateDocumentOutcome.NotRenderable)
                    throw new McpException(string.Join(" ", rendered.Reasons));
                return await DeliverAsync(context, caseId, workName, rendered.Artifact!, fromVersion.EstimateId, rendered.EstimateVersion!.Value,
                    garageFigures: false, limit, fromPage, cancellationToken);
            }
            throw new McpException("The action must be scale, compare, document or garage_figures.");
        }, cancellationToken);
    }

    /// <summary>Returns a printed document inline when it fits, recording the view only when it was delivered.</summary>
    private async Task<CallToolResult> DeliverAsync(
        AutomationActorContext context, Guid caseId, string workName, RenderedReportArtifact file, Guid estimateId, int estimateVersion,
        bool garageFigures, int limit, int? fromPage, CancellationToken cancellationToken)
    {
        const string noUrlStep = "Open it on the Case page.";
        var delivery = AutomationFileContent.CanDeliverInline("application/pdf", file.Pdf.Length, limit)
            ? await AutomationFileContent.DeliverWithoutUrlIfCompleteAsync(images, pdfText, file.SuggestedFileName, "application/pdf",
                file.Pdf.Length, file.Sha256, file.Pdf, limit, fromPage, cancellationToken)
            : AutomationFileContent.Withheld(file.SuggestedFileName, "application/pdf", file.Pdf.Length, file.Sha256, noUrlStep, null);
        if (!delivery.ContentIncluded)
            delivery = AutomationFileContent.Withheld(file.SuggestedFileName, "application/pdf", file.Pdf.Length, file.Sha256, noUrlStep, null);
        else
            await presentations.RecordPreviewedAsync(new(context.Actor, caseId, estimateId, estimateVersion, timeProvider.GetUtcNow())
            {
                GarageFigures = garageFigures,
            }, cancellationToken);
        return AutomationFileContent.ToResult(delivery, new EstimateDocumentPreviewToolResult(caseId, workName,
            estimateId, estimateVersion, file.SuggestedFileName, file.Pdf.Length,
            file.Sha256, delivery.ContentIncluded, delivery.Notice, context.TraceIdentifier));
    }

    private async Task<RepairSpecificationVersion> ResolveAsync(
        Guid caseId, CaseWorkSelector work, EstimatePreviewSelector selector, CancellationToken cancellationToken)
    {
        AutomationMcpErrors.RequireId(selector.EstimateId, "estimate identifier");
        var estimate = await estimates.FindAsync(caseId, work, selector.EstimateId, cancellationToken)
            ?? throw new McpException("The estimate was not found on this case.");
        if (selector.SnapshotId is not { } id) return estimate;
        AutomationMcpErrors.RequireId(id, "snapshot identifier");
        return (await snapshots.GetAsync(caseId, selector.EstimateId, id, cancellationToken))?.AsSpecification()
            ?? throw new McpException("The version was not found.");
    }

    private static EstimateComparisonToolItem MapComparison(RepairSpecificationComparison.Diff diff)
    {
        static EstimateLineChangeToolItem MapChange(RepairSpecificationComparison.LineChange change) =>
            new(AssessmentMcpTools.MapLine(change.From), AssessmentMcpTools.MapLine(change.To), change.ChangedFields);
        return new(diff.Added.Select(AssessmentMcpTools.MapLine).ToArray(), diff.Changed.Select(MapChange).ToArray(),
            diff.Removed.Select(AssessmentMcpTools.MapLine).ToArray(), diff.GrossFrom, diff.GrossTo,
            diff.Unchanged.Select(MapChange).ToArray(), diff.RateFrom, diff.RateTo, diff.GrossDelta);
    }

    private static CallToolResult PreviewResult(EstimatePreviewToolResult value)
    {
        var structured = JsonSerializer.SerializeToElement(value, PreviewJson);
        return new()
        {
            Content = [new TextContentBlock { Text = structured.GetRawText() }],
            StructuredContent = structured,
        };
    }
}
