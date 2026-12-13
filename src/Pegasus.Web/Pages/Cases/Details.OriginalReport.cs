using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The Original report box in the aside: one box on every Case with a marked
/// original report, or whose Audit exists, and the same on both of its views.
/// </summary>
public sealed partial class DetailsModel
{
    /// <summary>
    /// The header the page script repeats the address's <c>original</c> value
    /// in, so an act answered in place draws the report staff were reading.
    /// </summary>
    private const string OriginalReportHeader = "X-Pegasus-Original-Report";

    private const string OriginalReportView = "/Pages/Cases/Shared/_CaseOriginalReportBox.cshtml";

    private IReadOnlyList<MarkedOriginalReport> markedOriginalReports = [];

    /// <summary>
    /// The report the box is asked to show: a marked report's document
    /// occurrence, or <see cref="OriginalReportBoxView.OursKey"/>. A value that
    /// names none of them shows the box's own first choice.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "original")]
    public string? OriginalReportFilter { get; set; }

    private string? ChosenOriginalReport => string.IsNullOrWhiteSpace(OriginalReportFilter)
        ? Request.Headers[OriginalReportHeader].ToString()
        : OriginalReportFilter;

    /// <summary>The box, or null on a Case with no marked report and no Audit.</summary>
    public OriginalReportBoxView? OriginalReport => OriginalReportBoxView.Of(
        markedOriginalReports,
        Works is { HasAudit: true }
            ? new(PrimaryViewName, (IsPrimaryView ? CurrentReportGeneration : OtherReportGeneration)?.Snapshot)
            : null,
        ChosenOriginalReport,
        CanEditCaseFields);

    /// <summary>
    /// The <c>original</c> value the record's own links carry: the report
    /// shown while it is the one asked for, else none.
    /// </summary>
    public string? OriginalReportRoute => OriginalReport?.Shown.Key is { } shown
        && string.Equals(shown, ChosenOriginalReport, StringComparison.OrdinalIgnoreCase)
            ? shown
            : null;

    /// <summary>The primary work as the Views card and the box name it.</summary>
    public string PrimaryViewName => $"{PrimaryViewLabel} · {CurrentWorkflow!.Identity.Reference}";

    /// <summary>
    /// Whether a document's row offers Mark as original report: any current
    /// document not marked already.
    /// </summary>
    public static bool MayMarkAsOriginalReport(CaseFile file) =>
        file.Occurrence.SemanticRole != DocumentSemanticRole.AuditReport;

    /// <summary>The Case's marked reports, read only when one of its documents is marked.</summary>
    private Task<IReadOnlyList<MarkedOriginalReport>> ReadMarkedOriginalReportsAsync(
        Guid id, CancellationToken cancellationToken) =>
        CaseFiles.Current(Case?.Documents ?? [])
            .Any(file => file.Occurrence.SemanticRole == DocumentSemanticRole.AuditReport)
                ? originalReportQueries.ListAsync(id, cancellationToken)
                : Task.FromResult<IReadOnlyList<MarkedOriginalReport>>([]);

    /// <summary>
    /// Reads what the box alone draws, for the fragment that changes the
    /// report it shows. False when the Case is not this viewer's to read.
    /// </summary>
    private async Task<bool> LoadOriginalReportBoxAsync(
        Guid id, ActionActor actor, CancellationToken cancellationToken)
    {
        narrowFrame = await getCaseSectionFrame.ExecuteAsync(new(id, actor, WorkSelector), cancellationToken);
        if (narrowFrame is null)
        {
            return false;
        }

        using var reads = new BoundedReads(cancellationToken);
        var marked = reads.Start(token => originalReportQueries.ListAsync(id, token));
        var ours = Works is { HasAudit: true }
            ? reads.Start(token => reportGenerations.GetCurrentAsync(actor, id, CaseWorkSelector.Primary, token))
            : null;
        await reads.WhenAllAsync();
        markedOriginalReports = await marked;
        var generation = ours is null ? null : await ours;
        if (IsPrimaryView)
        {
            CurrentReportGeneration = generation;
        }
        else
        {
            OtherReportGeneration = generation;
        }
        return true;
    }

    /// <summary>
    /// The values of the box this save posts that staff changed, or null when
    /// they changed none, so a save of another section never names the report.
    /// The mileage's unit is saved with a mileage, never alone, and a changed
    /// mileage takes the unit shown beside it.
    /// </summary>
    private static CaseWorkspaceOriginalReport? SubmittedOriginalReport(
        Guid? occurrenceId,
        Dictionary<string, string?>? opened,
        Dictionary<string, string?>? posted)
    {
        if (occurrenceId is not { } report || posted is null)
        {
            return null;
        }

        var changed = posted
            .Where(value => (opened?.GetValueOrDefault(value.Key) ?? string.Empty) != (value.Value ?? string.Empty))
            .ToDictionary(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(posted.GetValueOrDefault(OriginalReportFields.Mileage)))
        {
            changed.Remove(OriginalReportFields.MileageUnit);
        }
        else if (changed.ContainsKey(OriginalReportFields.Mileage)
            && posted.TryGetValue(OriginalReportFields.MileageUnit, out var unit))
        {
            changed[OriginalReportFields.MileageUnit] = unit;
        }
        return changed.Count == 0 ? null : new(report, changed);
    }
}
