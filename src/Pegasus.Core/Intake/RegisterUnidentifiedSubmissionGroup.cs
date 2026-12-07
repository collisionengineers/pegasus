using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Core.Intake;

/// <summary>
/// Registers a submission group Unidentified once its members' files are in
/// Box holding: the one owner of that hold, whether the group's routing
/// resolved it Unidentified (<c>ProcessQueuedIntake</c>) or its escape window
/// closed first (<see cref="ReconcileGroupedImageIntake"/>). Nothing is held
/// while the group is pending, so every member stays in retained blob storage
/// until then. It holds the member receipts
/// the caller's pass already read and never reads the group or a member
/// receipt again. A photo link's group is never Unidentified: it is
/// neither held nor registered here.
/// </summary>
public sealed class RegisterUnidentifiedSubmissionGroup(
    ProcessIntake processIntake,
    IRegisterUnidentified registerUnidentified)
{
    /// <summary>
    /// Holds each of <paramref name="members"/> that holding requires, then
    /// registers <paramref name="request"/>. An unconfirmed hand-over throws
    /// before anything is registered, so the caller's retry runs both again.
    /// Returns whether the group was registered: one from a
    /// <paramref name="channel"/> that never becomes Unidentified is not.
    /// </summary>
    public async Task<bool> ExecuteAsync(
        IntakeSourceChannel channel,
        RegisterUnidentifiedRequest request,
        IEnumerable<IntakeReceipt> members,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(members);
        if (!PhotoCapture.PhotoCaptureIntakeRules.BecomesUnidentified(channel))
        {
            return false;
        }

        if (channel == IntakeSourceChannel.ManualUpload)
        {
            // For manual uploads, the guarded Unidentified write runs BEFORE
            // any Box holding call: a concurrent discard, staff decision, or
            // Case upload settles the group without uploading duplicates to
            // Box holding. If holding fails afterwards, a retry replays the
            // already-committed Unidentified item idempotently and finishes
            // holding.
            if ((await registerUnidentified.ExecuteIfEligibleAsync(request, cancellationToken)).Suppressed)
            {
                return false;
            }

            foreach (var member in members)
            {
                if (ProcessIntake.RequiresHolding(member, AutomaticCaseEvidencePromotionOutcome.NotApplicable))
                {
                    await processIntake.HoldAssetsAsync(member, cancellationToken);
                }
            }

            return true;
        }

        foreach (var member in members)
        {
            if (ProcessIntake.RequiresHolding(member, AutomaticCaseEvidencePromotionOutcome.NotApplicable))
            {
                await processIntake.HoldAssetsAsync(member, cancellationToken);
            }
        }

        return !(await registerUnidentified.ExecuteIfEligibleAsync(request, cancellationToken)).Suppressed;
    }
}
