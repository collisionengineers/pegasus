using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Web.Presentation;

/// <summary>
/// What the confirmation surface offers for one file's outcome — a report of
/// what already happened automatically, or the staff decision that is
/// genuinely open. Never a raw enum, GUID, or internal state name.
/// </summary>
public enum UploadOutcomeKind
{
    /// <summary>Still Received or Processing; nothing to confirm yet.</summary>
    Working,

    /// <summary>Automatically associated with a case at the automatic-association bar. Reported, not re-offered.</summary>
    Attached,

    /// <summary>Automatically registered as a new Image-initiated Case. Reported, not re-offered.</summary>
    ImageCaseRegistered,

    /// <summary>Automation abstained (no usable/unique VRM, or ambiguous instruction match with no candidate); routed to Unidentified for a staff decision there.</summary>
    NeedsReview,

    /// <summary>An Unidentified item was resolved to its recorded destination. Reported, not re-offered.</summary>
    Resolved,

    /// <summary>Automation abstained short of the unique-match bar, but named candidates. The staff decision this ticket offers: attach, with the operator free to choose a different case.</summary>
    PossibleMatch,

    /// <summary>No automatic match at all. The staff decision this ticket offers: create a case from what was uploaded.</summary>
    ReadyToCreate,

    /// <summary>Cannot become a case (blocked, unsupported, technical failure).</summary>
    CannotBecomeCase,

    /// <summary>The file itself failed to process.</summary>
    Failed
}

public sealed record UploadOutcomeAction(string Label, string Url);

/// <summary>
/// The staff decision to add the uploaded material to an existing case, found
/// by the confirmation surface's case search. Carried only where that
/// decision is genuinely open (no case located, or automation abstained short
/// of its bar) — an association automation already made at the accepted bar
/// is reported, never re-offered. The receipt named here is the one the link
/// applies to: for a registered Image-initiated Case that is its origin
/// receipt, so the existing link path also runs the merge transition.
/// </summary>
public sealed record UploadOutcomeAttach(
    Guid ReceiptId,
    long ReceiptVersion,
    IReadOnlyList<UploadCaseSuggestion>? Suggestions = null)
{
    public IReadOnlyList<UploadCaseSuggestion> SuggestedDestinations => Suggestions ?? [];
}

/// <summary>The Image intake a file was registered as, automatically, and where its record lives.</summary>
public sealed record UploadOutcomeRecord(string Reference, string State, string Url);

public sealed record UploadOutcomeView(
    UploadOutcomeKind Kind,
    string StateLabel,
    string Message,
    UploadOutcomeAction? PrimaryAction,
    UploadOutcomeAction? SecondaryAction,
    UploadOutcomeAttach? Attach = null,
    UploadOutcomeRecord? Record = null,
    Guid? UnidentifiedItemId = null)
{
    /// <summary>Whether this state is worth polling again — mirrors the existing Received/Processing refresh rule.</summary>
    public bool IsStillWorking => Kind == UploadOutcomeKind.Working;

    /// <summary>
    /// Whether the file still needs a staff decision — the states the group
    /// page folds into its one submission-level decision card.
    /// </summary>
    public bool IsOpenDecision => Kind
        is UploadOutcomeKind.NeedsReview
        or UploadOutcomeKind.PossibleMatch
        or UploadOutcomeKind.ReadyToCreate
        or UploadOutcomeKind.ImageCaseRegistered;
}

public interface IUploadOutcomeQueries
{
    /// <param name="status">The queued status already read for this file.</param>
    /// <param name="receipt">
    /// The file's receipt (its processed receipt, else its staged one), read
    /// once by the caller, which also needs it. Null when the record has not
    /// caught up with the queue status; it is not used for a file still
    /// Received or Processing, or one that Failed.
    /// </param>
    /// <param name="submissionGroupId">
    /// The submission group this file belongs to, when known, so a grouped
    /// image upload that was kept intact under one Unidentified reference
    /// (no usable/conflicting VRM across the whole group) is still found even
    /// though the Unidentified item is registered against the group, not the
    /// member. Null for a single-file upload.
    /// </param>
    Task<UploadOutcomeView> BuildAsync(
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="BuildAsync"/> for the files of one upload, in the order
    /// given, for the upload's one decision: the same state, words and actions.
    /// <see cref="UploadOutcomeAttach.Suggestions"/> may be left empty where it
    /// decides none of those, since the upload offers its own. The default
    /// builds each file in turn.
    /// </summary>
    async Task<IReadOnlyList<UploadOutcomeView>> BuildManyAsync(
        IReadOnlyList<(QueuedIntakeStatus Status, IntakeReceipt? Receipt)> files,
        IntakeSubmissionGroup group,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var views = new List<UploadOutcomeView>(files.Count);
        foreach (var (status, receipt) in files)
        {
            views.Add(await BuildAsync(status, receipt, group.Id, actor, cancellationToken));
        }

        return views;
    }
}

/// <summary>
/// Builds the confirmation-surface decision for one uploaded file from the
/// data the intake pipeline already recorded. Reads only — every action it
/// offers routes to the existing page that performs it (the upload surface's
/// own attach decision, <c>/Cases/Create</c> for a new Instruction-initiated case,
/// <c>/VehicleImages/{id}</c> and <c>/Unidentified/{id}</c> for their own
/// existing surfaces) rather than re-implementing any of those mutations.
/// </summary>
/// <remarks>
/// Automatic association may already have run for non-manual channels by the
/// time this is called. A manual upload keeps even a unique viable match for
/// an explicit staff confirmation, while <see cref="UploadOutcomeKind.Attached"/>
/// always reports an association that has already settled. A grouped image
/// upload can terminal-decide its members independently; this
/// builder decides each member on its own facts, whether it reads them for one
/// file or together for an upload.
/// </remarks>
public sealed class UploadOutcomeQueries(
    IImageIntakeQueries imageIntakeQueries,
    IUnidentifiedStore unidentifiedStore,
    IIntakeAssociationDestinationQueries destinations,
    IIntakeSubmissionGroupStore submissionGroups) : IUploadOutcomeQueries
{
    public Task<UploadOutcomeView> BuildAsync(
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        Task<IReadOnlyList<UploadCaseSuggestion>> Matches(IntakeReceipt file) =>
            SuggestionsAsync(file, actor, cancellationToken);
        var reads = new OutcomeReads(
            receiptId => imageIntakeQueries.GetByOriginReceiptAsync(receiptId, cancellationToken),
            origin => unidentifiedStore.GetByOriginAsync(origin, cancellationToken),
            file => submissionGroupId is { } matchGroupId
                ? submissionGroups.GetAsync(matchGroupId, cancellationToken)
                : submissionGroups.FindForMemberSourceAsync(file.SourceIdentity, cancellationToken),
            Matches,
            async file => await Matches(file));
        return BuildFromAsync(reads, status, receipt, submissionGroupId);
    }

    /// <summary>
    /// The files' image records and Unidentified items are each read together
    /// and the upload is the one already loaded. A match is asked for only where
    /// it decides the state, once for all the files it comes to the same for.
    /// </summary>
    public async Task<IReadOnlyList<UploadOutcomeView>> BuildManyAsync(
        IReadOnlyList<(QueuedIntakeStatus Status, IntakeReceipt? Receipt)> files,
        IntakeSubmissionGroup group,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(group);

        // Only a finished file with no Case yet reads anything further.
        var open = files
            .Where(file => file.Status.Status == QueuedIntakeStatusKind.Complete)
            .Select(file => file.Receipt)
            .OfType<IntakeReceipt>()
            .Where(receipt => receipt.CurrentCaseId is null)
            .ToArray();
        IReadOnlyDictionary<Guid, ImageIntakeDetail> records = new Dictionary<Guid, ImageIntakeDetail>();
        IReadOnlyDictionary<UnidentifiedOrigin, UnidentifiedItem> items =
            new Dictionary<UnidentifiedOrigin, UnidentifiedItem>();
        if (open.Length > 0)
        {
            records = await imageIntakeQueries.GetDetailsByOriginReceiptsAsync(
                open.Select(receipt => receipt.Id).ToArray(), cancellationToken);
            items = await unidentifiedStore.GetByOriginsAsync(
                open.Select(receipt => UnidentifiedOrigin.Receipt(receipt.Id))
                    .Append(UnidentifiedOrigin.SubmissionGroup(group.Id))
                    .ToArray(),
                cancellationToken);
        }

        Task<IReadOnlyList<UploadCaseSuggestion>>? uploadMatches = null;
        var reads = new OutcomeReads(
            receiptId => Task.FromResult(records.GetValueOrDefault(receiptId)),
            origin => Task.FromResult(items.GetValueOrDefault(origin)),
            _ => Task.FromResult<IntakeSubmissionGroup?>(group),
            file => IntakeAssociationDestinationPolicy.SuggestsFromUploadAlone(file)
                ? uploadMatches ??= SuggestionsAsync(file, actor, cancellationToken)
                : SuggestionsAsync(file, actor, cancellationToken),
            _ => Task.FromResult<IReadOnlyList<UploadCaseSuggestion>?>(null));

        // Everything read above is in hand, so each file reaches its match in
        // turn and the matches that are its own run together.
        return await Task.WhenAll(files.Select(
            file => BuildFromAsync(reads, file.Status, file.Receipt, group.Id)));
    }

    /// <summary>
    /// What one file's decision reads: from the stores for one file, or from
    /// what was read together for an upload. <c>Matches</c> answers where the
    /// suggestions decide the state; <c>Offered</c> only fills the offer.
    /// </summary>
    private sealed record OutcomeReads(
        Func<Guid, Task<ImageIntakeDetail?>> ImageRecord,
        Func<UnidentifiedOrigin, Task<UnidentifiedItem?>> Unidentified,
        Func<IntakeReceipt, Task<IntakeSubmissionGroup?>> Group,
        Func<IntakeReceipt, Task<IReadOnlyList<UploadCaseSuggestion>>> Matches,
        Func<IntakeReceipt, Task<IReadOnlyList<UploadCaseSuggestion>?>> Offered);

    private static async Task<UploadOutcomeView> BuildFromAsync(
        OutcomeReads reads,
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId)
    {
        switch (status.Status)
        {
            case QueuedIntakeStatusKind.Received:
                return new(
                    UploadOutcomeKind.Working,
                    "Received",
                    "The file is safely received and waiting for background processing.",
                    null,
                    null);
            case QueuedIntakeStatusKind.Processing:
                return new(
                    UploadOutcomeKind.Working,
                    "Processing",
                    "The file is being processed.",
                    null,
                    null);
            case QueuedIntakeStatusKind.Failed:
                return new(
                    UploadOutcomeKind.Failed,
                    "Failed",
                    OperatorLabels.IntakeFailure(status.FailureCode) + ".",
                    null,
                    null);
        }

        if (receipt is null)
        {
            // The record has not caught up with the queue status yet; the
            // caller re-renders "processing", which keeps the grouped page's
            // outcome-driven automatic refresh active for another read.
            return new(UploadOutcomeKind.Working, "Processing", "The file is being processed.", null, null);
        }

        return await BuildForReceiptAsync(reads, receipt, submissionGroupId);
    }

    private static async Task<UploadOutcomeView> BuildForReceiptAsync(
        OutcomeReads reads,
        IntakeReceipt receipt,
        Guid? submissionGroupId)
    {
        // The receipt's own CurrentCaseId is Core's reconciliation of the
        // accepted and staff-linked associations, so it alone decides whether
        // a case is already settled before any open decision is offered.
        if (receipt.CurrentCaseId is { } caseId)
        {
            return new(
                UploadOutcomeKind.Attached,
                "Associated with a case",
                OperatorLabels.AssociatedWithCase(
                    receipt.CurrentCaseReference,
                    receipt.AssociationWasStaffDecision),
                new("Open case", $"/Cases/{caseId:D}"),
                null);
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
            var detail = await reads.ImageRecord(receipt.Id);
            if (detail is { State: ImageInitiatedCaseState.MergedIntoInstructionCase, MergedIntoCaseId: { } mergedCaseId })
            {
                // A group member whose own receipt carries no case link still
                // reflects the group's settled destination once its
                // registered vehicle-image case has been merged into a Case
                // — reporting "registered as new" here would be stale.
                return new(
                    UploadOutcomeKind.Attached,
                    "Associated with a case",
                    OperatorLabels.AssociatedWithCase(detail.MergedIntoCaseReference, byStaffDecision: true),
                    new("Open case", $"/Cases/{mergedCaseId:D}"),
                    null);
            }
            if (detail is not null)
            {
                var message = detail.State == ImageInitiatedCaseState.AwaitingInstruction
                    ? $"This was registered as a new vehicle-image case, {detail.Record.ImageIntakeReference}. A staff member can explicitly add it to an existing case."
                    : $"This was registered as a new vehicle-image case, {detail.Record.ImageIntakeReference}.";
                return new(
                    UploadOutcomeKind.ImageCaseRegistered,
                    "Registered as a new vehicle-image case",
                    message,
                    new("View", $"/VehicleImages/{detail.Record.Id:D}"),
                    null,
                    detail.State == ImageInitiatedCaseState.AwaitingInstruction
                        ? new UploadOutcomeAttach(
                            detail.Record.Origin.ReceiptId,
                            receipt.Version,
                            await reads.Offered(receipt))
                        : null,
                    Record: new UploadOutcomeRecord(
                        detail.Record.ImageIntakeReference,
                        OperatorLabels.Upload.ImageIntakeState(detail.State),
                        $"/VehicleImages/{detail.Record.Id:D}"));
            }
        }

        var unidentified = await reads.Unidentified(UnidentifiedOrigin.Receipt(receipt.Id));
        if (unidentified is null && submissionGroupId is { } groupId)
        {
            unidentified = await reads.Unidentified(UnidentifiedOrigin.SubmissionGroup(groupId));
        }
        if (unidentified is { State: UnidentifiedState.Resolved })
        {
            var destination = unidentified.ResolutionTargetReference;
            return new(
                UploadOutcomeKind.Resolved,
                "Resolved",
                string.IsNullOrWhiteSpace(destination)
                    ? "This was resolved."
                    : $"This was resolved to {destination}.",
                new("View", $"/Unidentified/{unidentified.Id:D}"),
                null);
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
            var suggestions = await reads.Matches(receipt);
            if (suggestions.Count > 0)
            {
                return new(
                    UploadOutcomeKind.PossibleMatch,
                    "Choose a case destination",
                    "Choose a case destination. Select a viable existing case and confirm it, or search for a different existing case.",
                    null,
                    null,
                    new UploadOutcomeAttach(receipt.Id, receipt.Version, suggestions));
            }

            return new(
                UploadOutcomeKind.ReadyToCreate,
                "Choose a case destination",
                "Choose a case destination. No viable existing case was found, so you can create a new case from the extracted details.",
                new("Create a new case", $"/Cases/Create?receiptId={receipt.Id:D}"),
                null,
                new UploadOutcomeAttach(receipt.Id, receipt.Version, suggestions));
        }

        if (unidentified is { State: UnidentifiedState.Open })
        {
            // A manual image group is still an Unidentified decision until
            // staff supplies the registration or selects a viable Case. The
            // grouped confirmation owns that one decision, so it needs the
            // same bounded receipt/version input as other attachable states.
            // Keep the U state and never turn image-only material into a
            // new-Case proposal.
            var attach = isImageOnlyMaterial
                && receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
                && IntakeAssociationDestinationPolicy.CanOffer(receipt)
                ? new UploadOutcomeAttach(
                    receipt.Id,
                    receipt.Version,
                    await reads.Offered(receipt))
                : null;
            return new(
                UploadOutcomeKind.NeedsReview,
                "Needs review",
                "This could not be matched automatically and needs a staff decision.",
                new("Review", $"/Unidentified/{unidentified.Id:D}"),
                null,
                attach,
                UnidentifiedItemId: unidentified.Id);
        }

        if (isImageOnlyMaterial
            && receipt.SourceIdentity.Channel == IntakeSourceChannel.ManualUpload
            && receipt.Decision == IntakeDecision.NeedsSorting
            && unidentified is null)
        {
            // A manual upload whose images matched existing Cases waits
            // unregistered for one staff destination (operator, 11 October
            // 2026). Once staff decline the match, it is being processed.
            var group = await reads.Group(receipt);
            if (group?.ImageMatchDeclined is not null)
            {
                return new(
                    UploadOutcomeKind.Working,
                    "Processing",
                    "The submission is being processed.",
                    null,
                    null);
            }

            var matches = await reads.Matches(receipt);
            if (matches.Count > 0)
            {
                return new(
                    UploadOutcomeKind.PossibleMatch,
                    "Choose a case destination",
                    "Choose a case destination. Select a viable existing case and confirm it, or search for a different existing case.",
                    null,
                    null,
                    new UploadOutcomeAttach(receipt.Id, receipt.Version, matches));
            }
        }

        if (groupedImage && receipt.Decision == IntakeDecision.NeedsSorting)
        {
            // Durable evaluation completes before the bounded grouped-image
            // reconciliation pass. Until that pass records a Case, Image
            // Intake, or Unidentified destination, the group has no honest
            // terminal outcome and must not expose a staff decision.
            return new(
                UploadOutcomeKind.Working,
                "Processing",
                "The submission is being processed.",
                null,
                null);
        }

        if (receipt.CaseMatchDecision?.Outcome == CaseMatchOutcome.Ambiguous)
        {
            return new(
                UploadOutcomeKind.PossibleMatch,
                "Possible matching cases found",
                "More than one case could match this. Review the candidates and choose where it belongs.",
                null,
                null,
                new UploadOutcomeAttach(receipt.Id, receipt.Version));
        }

        // Mirrors Cases/Create.cshtml.cs's own eligibility check exactly:
        // OcrRequired is the hand-keyed case (little or no text was
        // extracted), allowed through alongside CanBecomeCase rather than
        // folded into it, so the two surfaces can never disagree about what
        // is still eligible to become a case.
        if (receipt.Decision == IntakeDecision.OcrRequired
            || IntakeDecisionPolicy.CanBecomeCase(receipt.Decision))
        {
            return new(
                UploadOutcomeKind.ReadyToCreate,
                "No matching case found",
                "No existing case matched this. Create one from what was uploaded.",
                new("Create a case", $"/Cases/Create?receiptId={receipt.Id:D}"),
                null,
                new UploadOutcomeAttach(receipt.Id, receipt.Version));
        }

        return new(
            UploadOutcomeKind.CannotBecomeCase,
            "Could not become a case",
            OperatorLabels.IntakeCannotBecomeCaseReason(receipt.Decision),
            new("Open file", $"/Received/{receipt.Id:D}/Source"),
            null);
    }

    private async Task<IReadOnlyList<UploadCaseSuggestion>> SuggestionsAsync(
        IntakeReceipt receipt,
        ActionActor actor,
        CancellationToken cancellationToken) =>
        (await destinations.GetSuggestedAsync(receipt, actor, cancellationToken))
            .Select(UploadCaseSuggestion.From)
            .ToArray();
}
