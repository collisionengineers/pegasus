using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Web.Pages.ImageIntake;

/// <summary>The source facts shared by a Vehicle images record and its destination Case.</summary>
public sealed record ImageIntakeSourceView(
    IntakeSourceChannel Channel,
    ImageIntakeSource? Chat,
    string? OriginalFileName,
    IncomingArtifactCustodyState OriginalCustody,
    IReadOnlyList<CasePhotoCaptureStory> PhotoCaptures,
    bool LinkCaptures);
