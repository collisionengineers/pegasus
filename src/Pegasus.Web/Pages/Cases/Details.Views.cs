using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// The two views of a Case once it has its Audit (v29 option 4): the default
/// view is the work the Case is on, the Audit it created; the primary view
/// reads and edits the first work (operator, 2 October 2026), which is the
/// Inspection of an Inspection + Audit Case and the first Audit of a standalone
/// Audit Case. Every read that depends on the view takes
/// <see cref="WorkSelector"/>, and every write posted from a view carries it
/// back (a hidden <c>view</c> field), writes that view's work and returns to it;
/// the aside's Views card reads the members here. A Case without an Audit has
/// one work, so the view changes nothing on it.
/// </summary>
public sealed partial class DetailsModel
{
    /// <summary>The primary view's <c>view</c> value on an Inspection + Audit Case.</summary>
    public const string InspectionViewKey = "inspection";

    /// <summary>The primary view's <c>view</c> value on a standalone Audit Case.</summary>
    public const string PrimaryViewKey = "primary";

    /// <summary>
    /// Which view the request addresses: the primary view's key, as a query
    /// value or a post's <c>view</c> field, else the default (the created Audit
    /// once one exists). <see cref="CaseViewRouteFilter"/> admits only the key
    /// of the Case's own type.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "view")]
    public string? ViewFilter { get; set; }

    /// <summary>The work every view-dependent read addresses.</summary>
    public CaseWorkSelector WorkSelector => WorkOf(ViewFilter);

    /// <summary>The Case's works, from whichever frame this response read.</summary>
    public CaseWorkSet? Works => Case?.Frame.Works ?? SectionFrame?.Works;

    /// <summary>The primary view of a Case that has its Audit.</summary>
    public bool IsPrimaryView => WorkSelector == CaseWorkSelector.Primary && Works?.HasAudit == true;

    /// <summary>The <c>view</c> value that addresses this Case's primary view.</summary>
    public string PrimaryViewRoute => PrimaryViewKeyOf(CurrentSummary?.CaseType);

    /// <summary>
    /// The primary work's name in the Views card and beside its documents: the
    /// Inspection, or on a standalone Audit Case its first Audit.
    /// </summary>
    public string PrimaryViewLabel => CurrentSummary?.CaseType == CaseType.Audit
        ? CaseWorkspaceLabels.Frame.AuditView
        : CaseWorkspaceLabels.Frame.InspectionView;

    /// <summary>
    /// The <c>view</c> value the record's own links and forms carry: the
    /// primary view's while it is shown, else none, so every other link
    /// and post lands on the default view.
    /// </summary>
    public string? ViewRoute => IsPrimaryView ? PrimaryViewRoute : null;

    /// <summary>The primary view's key for a Case of this type.</summary>
    public static string PrimaryViewKeyOf(CaseType? caseType) =>
        caseType == CaseType.Audit ? PrimaryViewKey : InspectionViewKey;

    /// <summary>The work a command posted from <paramref name="view"/> writes.</summary>
    public static CaseWorkSelector WorkOf(string? view) =>
        ViewRouteOf(view) is null ? CaseWorkSelector.Current : CaseWorkSelector.Primary;

    /// <summary>The view a command posted from <paramref name="view"/> returns to.</summary>
    public static string? ViewRouteOf(string? view)
    {
        var key = view?.Trim();
        return string.Equals(key, InspectionViewKey, StringComparison.OrdinalIgnoreCase)
            ? InspectionViewKey
            : string.Equals(key, PrimaryViewKey, StringComparison.OrdinalIgnoreCase)
                ? PrimaryViewKey
                : null;
    }

    /// <summary>
    /// The created Audit report's reference: <c>a.{Case/PO}</c>, or
    /// <c>ap.{base}</c> on a standalone Audit Case.
    /// </summary>
    public string? AuditReportReference => Case is { } details
        ? CaseReferenceFormat.ReportReference(details.Workflow.Identity, CaseWorkKind.Audit)
        : null;

    /// <summary>
    /// The Overview's Report sent fact: the primary work's own evidence in the
    /// primary view (Create audit moves it onto the primary work), else
    /// the workflow's.
    /// </summary>
    public ApprovedMailboxReportSentEvidence? ShownReportSentEvidence => IsPrimaryView
        ? Works?.Primary.ReportSentEvidence
        : CurrentWorkflow?.ReportSentEvidence;

    public DeclaredReportSend? ShownDeclaredReportSent => IsPrimaryView
        ? Works?.Primary.DeclaredReportSent
        : Works?.Current.DeclaredReportSent;
}
