using Pegasus.Core.Cases;
using Pegasus.Core.Notifications;
using Pegasus.Web.Pages.Cases;

namespace Pegasus.Web.Presentation;

/// <summary>
/// One thing a Case is missing, with the place on the Case that clears it: the
/// section, and the field or the tab inside it. Every page that lists what a
/// Case is missing draws these, so they name and open the same thing.
/// </summary>
/// <param name="View">
/// The view that records the field, where the Case has two reports: what a
/// Case is missing is read from its first report, and the Case opens on its
/// second. Null for a file, which both share, and on a Case with one report.
/// </param>
public sealed record CaseRequirement(string Title, string SectionKey, string? Field, string? Tab, string? View)
{
    private const string FilesSection = "files";
    private const string ImagesTab = "images";

    public string SectionLabel =>
        OperatorLabels.CaseWorkspace.Sections.First(section => section.Key == SectionKey).Label;

    /// <summary>Open the Case at the missing item, retaining any selected original across views.</summary>
    public string Href(Guid caseId, string? original = null)
    {
        var section = StaffNotificationPolicy.CaseRoute(caseId, SectionKey);
        if (original is not null)
        {
            section += $"&original={Uri.EscapeDataString(original)}";
        }
        return Field is not null ? $"{section}{(View is null ? null : $"&view={View}")}&field={Field}"
            : Tab is not null ? $"{section}#case-files-{Tab}"
            : section;
    }

    public static IReadOnlyList<CaseRequirement> Of(
        CaseReadinessEvaluation readiness, CaseType? caseType, bool hasAudit)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        var firstReport = hasAudit ? DetailsModel.PrimaryViewKeyOf(caseType) : null;
        return [.. readiness.Missing.Select(item => Of(item, firstReport))];
    }

    private static CaseRequirement Of(CaseReadinessItem item, string? firstReport) =>
        item.CaseDataFieldName is { } field
            ? new(
                item.Title,
                CaseWorkspaceLabels.Editors.SectionOf(field)
                    ?? throw new InvalidOperationException($"No Case section records '{field}'."),
                field,
                null,
                firstReport)
            // Everything else is a file, or the folder the files are kept in.
            : new(item.Title, FilesSection, null, item.Key == CaseReadinessItemKey.Images ? ImagesTab : null, null);
}
