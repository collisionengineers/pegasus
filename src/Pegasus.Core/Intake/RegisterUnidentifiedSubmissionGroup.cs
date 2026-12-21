using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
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
    IRegisterUnidentified registerUnidentified,
    IImageIntakeStore? imageIntakeStore = null)
{
    private readonly ProcessIntake processIntake = processIntake ?? throw new ArgumentNullException(nameof(processIntake));
    private readonly IRegisterUnidentified registerUnidentified = registerUnidentified ?? throw new ArgumentNullException(nameof(registerUnidentified));

    internal IDisposable BeginHoldingFolderSweep() => processIntake.BeginGroupedHoldingFolderSweep();

    /// <summary>
    /// For a manual upload, checks the settled/superseded state under the
    /// settlement lock before any Box holding call; then holds each of
    /// <paramref name="members"/> that holding requires (confirmed custody
    /// before publishing a U-item); then registers <paramref name="request"/>
    /// through the guarded Unidentified writer. An unconfirmed hand-over
    /// throws before anything is registered, so the caller's retry runs both
    /// again. Returns whether the group was registered.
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

        var memberList = members as IReadOnlyList<IntakeReceipt> ?? members.ToArray();
        if (channel == IntakeSourceChannel.ManualUpload
            && imageIntakeStore is not null
            && memberList.Count > 0)
        {
            var requireFullGroupCoverage = request.Origin.Kind == UnidentifiedOriginKind.SubmissionGroup
                && string.Equals(request.SafeDetail.Trim(),
                    ImageIntakeGroupRoutingPolicy.ProcessingIncomplete, StringComparison.Ordinal);
            if (await imageIntakeStore.TrySettleManualUploadAsync(
                memberList[0].SourceIdentity,
                ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                requireFullGroupCoverage,
                cancellationToken))
            {
                return false;
            }
        }

        foreach (var member in memberList)
        {
            if (ProcessIntake.RequiresHolding(member, AutomaticCaseEvidencePromotionOutcome.NotApplicable))
            {
                await processIntake.HoldAssetsAsync(member, cancellationToken);
            }
        }

        return !(await registerUnidentified.ExecuteIfEligibleAsync(request, cancellationToken)).Suppressed;
    }
}
