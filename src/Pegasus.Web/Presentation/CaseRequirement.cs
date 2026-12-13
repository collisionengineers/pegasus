using Pegasus.Core.Cases;
using Pegasus.Core.Notifications;

namespace Pegasus.Web.Presentation;

/// <summary>
/// One thing a Case is missing, with the place on the Case that clears it: the
/// section, and the field or the tab inside it. Every page that lists what a
/// Case is missing draws these, so they name and open the same thing.
/// </summary>
public sealed record CaseRequirement(string Title, string SectionKey, string? Field, string? Tab)
{
    private const string FilesSection = "files";
    private const string ImagesTab = "images";

    public string SectionLabel =>
        OperatorLabels.CaseWorkspace.Sections.First(section => section.Key == SectionKey).Label;

    /// <summary>The Case opened at the place, for a link from another page.</summary>
    public string Href(Guid caseId)
    {
        var section = StaffNotificationPolicy.CaseRoute(caseId, SectionKey);
        return Field is not null ? $"{section}&field={Field}"
            : Tab is not null ? $"{section}#case-files-{Tab}"
            : section;
    }

    public static IReadOnlyList<CaseRequirement> Of(CaseReadinessEvaluation readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);
        return [.. readiness.Missing.Select(Of)];
    }

    private static CaseRequirement Of(CaseReadinessItem item) =>
        item.CaseDataFieldName is { } field
            ? new(
                item.Title,
                CaseWorkspaceLabels.Editors.SectionOf(field)
                    ?? throw new InvalidOperationException($"No Case section records '{field}'."),
                field,
                null)
            // Everything else is a file, or the folder the files are kept in.
            : new(item.Title, FilesSection, null, item.Key == CaseReadinessItemKey.Images ? ImagesTab : null);
}
