using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Web.Pages.Cases;
using Pegasus.Core.Identity;
using GlassLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession;

namespace Pegasus.Web.Pages.Integrations.Glass;

/// <summary>
/// What the Glass's window shows while it waits (Shared/_GlassWaiting): the
/// status words, the Case it belongs to, and the addresses its script reads.
/// A window that waits on provider work names where it asks and where it
/// goes; a window handing its outcome back names the Case address; the window
/// drawn at the press names neither.
/// </summary>
public sealed record GlassWaitingView(string Words, string? CaseLine)
{
    public string? StateUrl { get; init; }

    public string? GoUrl { get; init; }

    public string? ReturnUrl { get; init; }

    /// <summary>How far a build has gone ("12 of 34"); null while none runs.</summary>
    public string? Progress { get; init; }

    /// <summary>The line asking staff to keep the window open; absent as the window leaves.</summary>
    public bool KeepOpen { get; init; } = true;

    /// <summary>The provider returns to the same work, even if Create audit ran while the window was open.</summary>
    public static async Task<(string? CaseLine, string? View)> ReadReturnAsync(
        IGetCaseSectionFrame frames, ActionActor actor, GlassRepairEstimateSession session,
        CancellationToken cancellationToken)
    {
        var frame = await frames.ExecuteAsync(new(session.CaseId, actor), cancellationToken);
        if (frame is null)
        {
            return (null, null);
        }
        var view = session.Work == CaseWorkSelector.Primary && frame.Works?.HasAudit == true
            ? DetailsModel.PrimaryViewKeyOf(frame.Summary.CaseType)
            : null;
        return (GlassLabels.CaseLine(frame.Summary.Reference, frame.Summary.Registration), view);
    }

    /// <summary>
    /// The Case line for a window, read with the Case's frame; null when the
    /// Case cannot be read, so the window says nothing rather than failing.
    /// </summary>
    public static async Task<string?> CaseLineAsync(
        IGetCaseSectionFrame frames, ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var frame = await frames.ExecuteAsync(new(caseId, actor), cancellationToken);
        return frame is null ? null : GlassLabels.CaseLine(frame.Summary.Reference, frame.Summary.Registration);
    }
}
