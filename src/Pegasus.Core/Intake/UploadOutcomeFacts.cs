using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

/// <summary>What one uploaded file's outcome is, as the intake records decide it.</summary>
public enum UploadOutcomeFact
{
    /// <summary>Nothing to decide yet: still arriving, processing, or waiting for a pass.</summary>
    Working,

    /// <summary>The file itself failed to process.</summary>
    Failed,

    /// <summary>Associated with a Case already, by the pipeline or by a staff decision. Reported, not re-offered.</summary>
    Attached,

    /// <summary>Registered as a Vehicle images record.</summary>
    ImageCaseRegistered,

    /// <summary>An Unidentified item was resolved to its recorded destination.</summary>
    Resolved,

    /// <summary>Routed to an open Unidentified item for a staff decision there.</summary>
    NeedsReview,

    /// <summary>Candidates were named; the staff decision is to attach, with another Case free to choose.</summary>
    PossibleMatch,

    /// <summary>No Case matched; the staff decision is to create a Case from what was uploaded.</summary>
    ReadyToCreate,

    /// <summary>The file cannot become a Case.</summary>
    CannotBecomeCase
}

/// <summary>Why a file is still working: each is a different thing for a reader.</summary>
public enum UploadWorkingReason
{
    Received,
    Processing,
    RecordBehind,
    SubmissionProcessing
}

/// <summary>Why candidates are offered.</summary>
public enum UploadPossibleMatchReason
{
    /// <summary>A manual upload, or an image upload that matched existing Cases: the reader chooses a destination.</summary>
    AChoiceToMake,

    /// <summary>The match evaluation found more than one Case.</summary>
    Ambiguous
}

/// <summary>Why a new Case may be created.</summary>
public enum UploadReadyToCreateReason
{
    /// <summary>A manual upload with no viable existing Case.</summary>
    NoViableCase,

    /// <summary>No existing Case matched.</summary>
    NoMatch
}

/// <summary>
/// One uploaded file's outcome as the intake pipeline already recorded it,
/// with what the staff attach decision needs when it is open: the receipt the
/// link applies to and its version, and the destinations suggested. Labels,
/// sentences and addresses are not here; the reader's page supplies them.
/// </summary>
public sealed record UploadOutcomeFacts(
    UploadOutcomeFact Fact,
    IntakeReceipt? Receipt = null,
    UploadWorkingReason? Working = null,
    string? FailureCode = null,
    Guid? CaseId = null,
    string? CaseReference = null,
    bool? AssociatedByStaffDecision = null,
    ImageIntakeDetail? ImageIntake = null,
    UnidentifiedItem? Unidentified = null,
    Guid? AttachReceiptId = null,
    long AttachReceiptVersion = 0,
    IReadOnlyList<IntakeAssociationDestination>? Suggestions = null,
    UploadPossibleMatchReason? PossibleMatch = null,
    UploadReadyToCreateReason? ReadyToCreate = null)
{
    /// <summary>
    /// The staff decision to add this file to an existing Case or Triage Case
    /// is open: the file may be attached, to a suggested Case or one found.
    /// </summary>
    public bool OffersAttach => AttachReceiptId is not null;

    /// <summary>
    /// The file is still moving towards an outcome: a reader asks again.
    /// </summary>
    public bool IsStillWorking => Fact == UploadOutcomeFact.Working;
}

public interface IUploadOutcomeFacts
{
    /// <param name="status">The queued status already read for this file.</param>
    /// <param name="receipt">
    /// The file's receipt, its processed receipt or else its staged one, read
    /// once by the caller, which also needs it. Null when the record has not
    /// caught up with the queue status; it is not used for a file still
    /// Received or Processing, or one that Failed.
    /// </param>
    /// <param name="submissionGroupId">
    /// The submission group this file belongs to, when known, so a grouped
    /// image upload kept intact under one Unidentified reference is still
    /// found. Null for a single-file upload.
    /// </param>
    Task<UploadOutcomeFacts> BuildAsync(
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Decides one uploaded file's outcome from what the intake pipeline already
/// recorded. Reads only; every act it leaves open is performed by the surface
/// that owns it. Automatic association may already have run for non-manual
/// channels by the time this is read. A manual upload keeps even a unique
/// viable match for an explicit staff confirmation, while
/// <see cref="UploadOutcomeFact.Attached"/> always reports an association that
/// has already settled. A grouped image upload can terminal-decide its members
/// independently; this is read once per member.
/// </summary>
public sealed class UploadOutcomeFactsQueries(
    IImageIntakeQueries imageIntakeQueries,
    IUnidentifiedStore unidentifiedStore,
    IIntakeAssociationDestinationQueries destinations,
    IIntakeSubmissionGroupStore submissionGroups) : IUploadOutcomeFacts
{
    public async Task<UploadOutcomeFacts> BuildAsync(
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);

        switch (status.Status)
        {
            case QueuedIntakeStatusKind.Received:
                return new(UploadOutcomeFact.Working, Working: UploadWorkingReason.Received);
            case QueuedIntakeStatusKind.Processing:
                return new(UploadOutcomeFact.Working, Working: UploadWorkingReason.Processing);
            case QueuedIntakeStatusKind.Failed:
                return new(UploadOutcomeFact.Failed, FailureCode: status.FailureCode);
        }

        if (receipt is null)
        {
            // The record has not caught up with the queue status yet; the reader
            // goes on showing the file as being processed.
            return new(UploadOutcomeFact.Working, Working: UploadWorkingReason.RecordBehind);
        }

        return await BuildForReceiptAsync(receipt, submissionGroupId, actor, cancellationToken);
    }

    private async Task<UploadOutcomeFacts> BuildForReceiptAsync(
        IntakeReceipt receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        // The receipt's own CurrentCaseId is Core's reconciliation of the
        // accepted and staff-linked associations, so it alone decides whether
        // a case is already settled before any open decision is offered.
        if (receipt.CurrentCaseId is { } caseId)
        {
            return new(
                UploadOutcomeFact.Attached,
                receipt,
                CaseId: caseId,
                CaseReference: receipt.CurrentCaseReference,
                AssociatedByStaffDecision: receipt.AssociationWasStaffDecision);
        }

        // Not gated on the ImageIntakeRegistered decision alone: a member of
        // a group registered as one unit can briefly keep its own pre-group
        // NeedsSorting decision, while the registration (resolved through the
        // group membership) is already this file's settled truth. The
        // group-membership fallback only exists for grouped uploads, so a
        // single-file upload that was not registered skips the lookup; and
        // the Core-owned image-only-material rule (not a media-type sniff)
        // keeps an instruction document in a mixed group from being
        // mislabelled with the images' registration.
        var isImageOnlyMaterial = ImageIntakeLifecycleRules.IsImageOnlyMaterial(receipt);
        var groupedImage = submissionGroupId is not null && isImageOnlyMaterial;
        if (receipt.Decision == IntakeDecision.ImageIntakeRegistered || groupedImage)
        {
            var detail = await imageIntakeQueries.GetByOriginReceiptAsync(receipt.Id, cancellationToken);
            if (detail is { State: ImageInitiatedCaseState.MergedIntoInstructionCase, MergedIntoCaseId: { } mergedCaseId })
            {
                // A group member whose own receipt carries no case link still
                // reflects the group's settled destination once its
                // registered record has been merged into a Case.
                return new(
                    UploadOutcomeFact.Attached,
                    receipt,
                    CaseId: mergedCaseId,
                    CaseReference: detail.MergedIntoCaseReference,
                    AssociatedByStaffDecision: true,
                    ImageIntake: detail);
            }

            if (detail is not null)
            {
                // A record still awaiting its Case can be added to an existing
                // one by staff; for a registered record that is the link on
                // its origin receipt, which also runs the merge transition.
                var awaiting = detail.State == ImageInitiatedCaseState.AwaitingInstruction;
                return new(
                    UploadOutcomeFact.ImageCaseRegistered,
                    receipt,
                    ImageIntake: detail,
                    AttachReceiptId: awaiting ? detail.Record.Origin.ReceiptId : null,
                    AttachReceiptVersion: receipt.Version,
                    Suggestions: awaiting ? await SuggestionsAsync(receipt, actor, cancellationToken) : null);
            }
        }

        var unidentified = await unidentifiedStore.GetByOriginAsync(
            UnidentifiedOrigin.Receipt(receipt.Id), cancellationToken);
        if (unidentified is null && submissionGroupId is { } groupId)
        {
            unidentified = await unidentifiedStore.GetByOriginAsync(
                UnidentifiedOrigin.SubmissionGroup(groupId), cancellationToken);
        }

        if (unidentified is { State: UnidentifiedState.Resolved })
        {
            return new(UploadOutcomeFact.Resolved, receipt, Unidentified: unidentified);
        }

        // A manual upload never treats even a unique recorded match as an
        // automatic destination. Its ordinary instruction-bearing material
        // therefore remains here until staff confirm a viable existing Case,
        // or (only if none is viable) explicitly accept the extracted new-Case
        // proposal. This intentionally precedes an open automatic
        // Unidentified item: the upload screen owns this manual decision.
        // Image-only material remains with Image Intake/Unidentified, whose
        // pending and review states are not manual case-creation proposals.
        if (!isImageOnlyMaterial
            && receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
            && (receipt.Decision == IntakeDecision.OcrRequired
                || receipt.Decision == IntakeDecision.NeedsSorting
                || IntakeDecisionPolicy.CanBecomeCase(receipt.Decision)))
        {
            var suggestions = await SuggestionsAsync(receipt, actor, cancellationToken);
            return suggestions.Count > 0
                ? new(
                    UploadOutcomeFact.PossibleMatch,
                    receipt,
                    AttachReceiptId: receipt.Id,
                    AttachReceiptVersion: receipt.Version,
                    Suggestions: suggestions,
                    PossibleMatch: UploadPossibleMatchReason.AChoiceToMake)
                : new(
                    UploadOutcomeFact.ReadyToCreate,
                    receipt,
                    AttachReceiptId: receipt.Id,
                    AttachReceiptVersion: receipt.Version,
                    Suggestions: suggestions,
                    ReadyToCreate: UploadReadyToCreateReason.NoViableCase);
        }

        if (unidentified is { State: UnidentifiedState.Open })
        {
            // A manual image group is still an Unidentified decision until
            // staff supplies the registration or selects a viable Case. The
            // grouped confirmation owns that one decision, so it needs the
            // same bounded receipt and version input as other attachable
            // states. The item's state stands, and image-only material never
            // becomes a new-Case proposal.
            var attachable = isImageOnlyMaterial
                && receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
                && IntakeAssociationDestinationPolicy.CanOffer(receipt);
            return new(
                UploadOutcomeFact.NeedsReview,
                receipt,
                Unidentified: unidentified,
                AttachReceiptId: attachable ? receipt.Id : null,
                AttachReceiptVersion: receipt.Version,
                Suggestions: attachable ? await SuggestionsAsync(receipt, actor, cancellationToken) : null);
        }

        if (isImageOnlyMaterial
            && receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
            && receipt.Decision == IntakeDecision.NeedsSorting
            && unidentified is null)
        {
            // A manual upload whose images matched existing Cases waits
            // unregistered for one staff destination. Once staff decline the
            // match, it is being processed.
            var group = submissionGroupId is { } matchGroupId
                ? await submissionGroups.GetAsync(matchGroupId, cancellationToken)
                : await submissionGroups.FindForMemberSourceAsync(receipt.SourceIdentity, cancellationToken);
            if (group?.ImageMatchDeclined is not null)
            {
                return new(UploadOutcomeFact.Working, receipt, Working: UploadWorkingReason.SubmissionProcessing);
            }

            var matches = await SuggestionsAsync(receipt, actor, cancellationToken);
            if (matches.Count > 0)
            {
                return new(
                    UploadOutcomeFact.PossibleMatch,
                    receipt,
                    AttachReceiptId: receipt.Id,
                    AttachReceiptVersion: receipt.Version,
                    Suggestions: matches,
                    PossibleMatch: UploadPossibleMatchReason.AChoiceToMake);
            }
        }

        if (groupedImage && receipt.Decision == IntakeDecision.NeedsSorting)
        {
            // Durable evaluation completes before the bounded grouped-image
            // reconciliation pass. Until that pass records a Case, Image
            // Intake, or Unidentified destination, the group has no honest
            // terminal outcome and must not expose a staff decision.
            return new(UploadOutcomeFact.Working, receipt, Working: UploadWorkingReason.SubmissionProcessing);
        }

        if (receipt.CaseMatchDecision?.Outcome == CaseMatchOutcome.Ambiguous)
        {
            return new(
                UploadOutcomeFact.PossibleMatch,
                receipt,
                AttachReceiptId: receipt.Id,
                AttachReceiptVersion: receipt.Version,
                PossibleMatch: UploadPossibleMatchReason.Ambiguous);
        }

        // Mirrors the Create page's own eligibility check exactly: OcrRequired
        // is the hand-keyed case (little or no text was extracted), allowed
        // through alongside CanBecomeCase rather than folded into it, so the
        // two surfaces can never disagree about what is still eligible to
        // become a case.
        if (receipt.Decision == IntakeDecision.OcrRequired
            || IntakeDecisionPolicy.CanBecomeCase(receipt.Decision))
        {
            return new(
                UploadOutcomeFact.ReadyToCreate,
                receipt,
                AttachReceiptId: receipt.Id,
                AttachReceiptVersion: receipt.Version,
                ReadyToCreate: UploadReadyToCreateReason.NoMatch);
        }

        return new(UploadOutcomeFact.CannotBecomeCase, receipt);
    }

    private async Task<IReadOnlyList<IntakeAssociationDestination>> SuggestionsAsync(
        IntakeReceipt receipt,
        ActionActor actor,
        CancellationToken cancellationToken) =>
        await destinations.GetSuggestedAsync(receipt, actor, cancellationToken);
}

/// <summary>The conditions on the acts a single upload's review offers.</summary>
public static class UploadReviewActs
{
    /// <summary>
    /// The file awaits its decision: processed, with an add-to-Case decision
    /// open, which is when its review is in the decision phase.
    /// </summary>
    public static bool AwaitsDecision(QueuedIntakeStatus status, UploadOutcomeFacts? outcome) =>
        status.Status == QueuedIntakeStatusKind.Complete
        && outcome is { OffersAttach: true }
        && outcome.Fact is not (UploadOutcomeFact.Working or UploadOutcomeFact.Attached);

    /// <summary>
    /// The file still expects another try: received or processing, with a
    /// retry due.
    /// </summary>
    public static bool IsRetrying(QueuedIntakeStatus status) =>
        status is { Status: QueuedIntakeStatusKind.Received or QueuedIntakeStatusKind.Processing, RetryDueAtUtc: not null };
}

/// <summary>Which skipped picture on which upload surface a staff member confirms.</summary>
public sealed record SkippedPictureOverrideRequest(
    Guid SurfaceId,
    bool Group,
    Guid FilingId,
    Guid ConfirmedCaseId,
    long? ExpectedCaseVersion,
    ActionActor Actor);

/// <summary>Why a skipped picture was not confirmed on a Case.</summary>
public enum SkippedPictureOverrideRefusal
{
    /// <summary>The picture was confirmed already; nothing is left to do.</summary>
    AlreadyOverridden,

    /// <summary>Not a picture this upload left out on that Case, or not at the version reviewed.</summary>
    NotOffered
}

/// <summary>
/// What confirming a skipped picture did. Confirmed is true when the picture
/// is filed on the Case after all.
/// </summary>
public sealed record SkippedPictureOverrideOutcome(bool Confirmed, SkippedPictureOverrideRefusal? Refusal);

/// <summary>
/// Confirm on a Case a picture an upload left out because the Case already
/// held it (<see cref="IUploadImageReview"/>'s offers). The staff member's
/// authority on that Case or Triage Case is claimed for the one change under
/// <see cref="OneCommandEditAuthority"/>, as every change there is; the
/// store's own staff rule stands. Repeats and automatically discarded uploads
/// keep the behaviour the store already gives them.
/// </summary>
public sealed class OverrideSkippedUploadPicture(
    IUploadImageReview images,
    OneCommandEditAuthority authority)
{
    /// <summary>
    /// Whether the upload left out the picture staged under this receipt:
    /// it is among the offers and has not been confirmed.
    /// </summary>
    public static bool IsOmitted(IReadOnlyList<UploadImageOffer> pictures, Guid stagedReceiptId) =>
        pictures.Any(item => item.StagedReceiptId == stagedReceiptId && !item.Overridden);

    public async Task<SkippedPictureOverrideOutcome> ExecuteAsync(
        SkippedPictureOverrideRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var pictures = await images.ListAsync(request.SurfaceId, request.Group, request.Actor, cancellationToken);
        var picture = pictures.SingleOrDefault(item =>
            item.FilingId == request.FilingId && item.CaseId == request.ConfirmedCaseId);
        if (picture is { Overridden: true })
        {
            return new(false, SkippedPictureOverrideRefusal.AlreadyOverridden);
        }

        if (picture is null || picture.CaseVersion != request.ExpectedCaseVersion)
        {
            return new(false, SkippedPictureOverrideRefusal.NotOffered);
        }

        var claim = await authority.ClaimAsync(
            picture.CaseId,
            picture.IsTriage,
            picture.CaseVersion,
            request.Actor,
            $"override-claim:{Guid.NewGuid():N}",
            cancellationToken);
        await images.OverrideAsync(
            new(request.SurfaceId, request.Group, request.FilingId, claim.Token),
            picture.CaseId,
            claim.Version,
            request.Actor,
            cancellationToken);
        return new(true, null);
    }
}
