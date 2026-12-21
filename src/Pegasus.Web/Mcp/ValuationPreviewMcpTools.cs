using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record ValuationPreviewToolResult(
    Guid CaseId,
    ValuationPreview Preview,
    string CorrelationId);

internal sealed record ValuationPreviewSelection(
    [property: Description("The recorded guide card's valuationId (pegasus_valuation_list); omit for an unsaved card and supply guideSource and guideRetailValue.")] Guid? GuideValuationId,
    [property: Description("The basis card's source, for an unsaved card: Glasses, Cazana, Brego, SuperCap, Cap or ManualMarketResearch.")] string? GuideSource,
    [property: Description("Whether commercial VAT applies.")] bool CommercialVat,
    [property: Description("A prior total-loss percentage deduction, if any: 0.10 or 0.20.")] decimal? PriorTotalLossPercentage,
    [property: Description("Additions to the basis value.")] IReadOnlyList<ValuationAdditionToolInput>? Additions,
    [property: Description("Condition deduction in pounds.")] decimal ConditionDeduction);

[McpServerToolType]
internal sealed class ValuationPreviewMcpTools(
    IGetCaseHeader getCaseHeader,
    IPreviewValuationCalculation preview,
    AutomationMcpAuditor auditor)
{
    [McpServerTool(
        Name = "pegasus_valuation_preview",
        Title = "Preview valuation",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Preview the valuation calculation using a basis from pegasus_valuation_list or an unsaved card. The preview is what the Save will use.")]
    public async Task<ValuationPreviewToolResult> PreviewAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        ValuationPreviewSelection selection,
        [Description("The basis card's retail as typed, even unsaved.")] decimal? guideRetailValue = null,
        [Description("The claimant's VAT position as the form holds it.")] bool? claimantVatRegistered = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_valuation_preview", AutomationMcpAuditor.Resource(caseId), async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(
                    getCaseHeader, caseId, context.Actor, work, cancellationToken);
                ValuationPreview result;
                try
                {
                    var adoption = new ValuationAdoptionToolInput(selection.GuideValuationId, selection.GuideSource,
                        selection.CommercialVat, selection.PriorTotalLossPercentage, selection.Additions, selection.ConditionDeduction);
                    result = await preview.ExecuteAsync(new(caseId, context.Actor, ValuationMcpTools.SelectionOf(adoption))
                    {
                        GuideRetailValue = guideRetailValue,
                        ClaimantVatRegistered = claimantVatRegistered,
                        Work = selector,
                    }, cancellationToken);
                }
                catch (ValuationPresetException)
                {
                    throw new McpException(CaseWorkspaceLabels.Valuation.PresetChanged);
                }
                catch (KeyNotFoundException)
                {
                    throw new McpException(CaseWorkspaceLabels.Valuation.BasisGone);
                }
                return new ValuationPreviewToolResult(caseId, result, context.TraceIdentifier);
            }, cancellationToken);
    }
}
