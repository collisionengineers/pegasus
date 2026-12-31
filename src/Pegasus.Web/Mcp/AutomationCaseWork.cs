using ModelContextProtocol;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using DetailsModel = Pegasus.Web.Pages.Cases.DetailsModel;

namespace Pegasus.Web.Mcp;

internal static class AutomationCaseWork
{
    /// <summary>The <c>work</c> argument of every tool that acts on one work.</summary>
    internal const string WorkDescription =
        "current (the default; the Audit once a Case has one), inspection (the Inspection report of an Inspection + Audit Case that has its Audit) or primary (the first report of a standalone Audit Case that has its second Audit).";

    /// <summary>
    /// The work a tool's <c>work</c> argument names, and that name. The primary
    /// work is named by its Case type's own key, as the Case page's view is; the
    /// other type's key is refused.
    /// </summary>
    internal static async Task<(CaseWorkSelector Selector, string Name)> ReadWorkAsync(
        IGetCaseHeader getCaseHeader,
        Guid caseId,
        ActionActor actor,
        string? work,
        CancellationToken cancellationToken)
    {
        var named = work?.Trim();
        if (named is null or "" or "current")
        {
            return (CaseWorkSelector.Current, "current");
        }
        var header = await getCaseHeader.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The case was not found.");
        var key = DetailsModel.PrimaryViewKeyOf(header.Summary.CaseType);
        return named == key
            ? (CaseWorkSelector.Primary, key)
            : throw new McpException($"The work must be current or {key}.");
    }

    /// <summary>The name a recorded act's work goes by now: its Audit makes the primary work a past one.</summary>
    internal static async Task<string> NameOfAsync(
        IGetCaseHeader getCaseHeader,
        Guid caseId,
        ActionActor actor,
        CaseWorkKind workKind,
        CancellationToken cancellationToken)
    {
        var header = await getCaseHeader.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The case was not found.");
        return workKind == CaseWorkKind.Primary && header.Works?.HasAudit == true
            ? DetailsModel.PrimaryViewKeyOf(header.Summary.CaseType)
            : "current";
    }
}
