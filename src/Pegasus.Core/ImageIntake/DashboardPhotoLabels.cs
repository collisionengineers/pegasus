using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Core.ImageIntake;

/// <summary>A label is retained as evidence; it does not decide which photographs are read.</summary>
public static class DashboardPhotoLabels
{
    public static bool IsDashboard(PhotoCaptureItemKind? kind, string? principalCode, string? fileName) =>
        kind == PhotoCaptureItemKind.Dashboard || (principalCode?.ToUpperInvariant() switch
        {
            "QDOS" => QdosInstructionExtractionPolicy.NamesDashboardPhoto(fileName),
            "AMS" => AmsInstructionExtractionPolicy.NamesDashboardPhoto(fileName),
            _ => false
        });
}
