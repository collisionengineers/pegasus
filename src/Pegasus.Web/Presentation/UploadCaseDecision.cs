using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

/// <summary>
/// One suggestion the case search offers as the operator types. The id is a
/// form value only; every displayed part is the business reference and its
/// surrounding facts, never an internal identifier.
/// </summary>
public sealed record UploadCaseSuggestion(
    Guid CaseId,
    string Reference,
    string? Registration,
    string? Claimant,
    string Stage,
    long? Version = null,
    string? Principal = null)
{
    public static UploadCaseSuggestion From(IntakeAssociationDestination item) =>
        new(
            item.CaseId,
            item.Reference,
            item.Registration,
            item.Claimant,
            OperatorLabels.AssociationDestinationState(item),
            item.Version,
            item.Principal);
}

public sealed record UploadCaseAttachResult(
    bool Succeeded,
    string Message,
    Guid? CaseId = null);

/// <summary>The reviewed identity carried by an attach confirmation form.</summary>
public sealed record UploadCaseAttachmentInput(
    Guid OperationId,
    long ExpectedReceiptVersion,
    long ExpectedCaseVersion);

/// <summary>
/// The server-rendered second step used when a non-script form supplies a
/// typed reference. Resolving text is not consent to write.
/// </summary>
public sealed record UploadCaseAttachmentConfirmation(
    Guid ReceiptId,
    Guid CaseId,
    string Reference,
    UploadCaseAttachmentInput Input,
    UploadCaseSuggestion? Target = null);

/// <summary>
/// Values a failed first confirmation must retain.  This is deliberately not
/// an authority token: the next post still resolves the receipt and target
/// afresh.  It only prevents a recoverable validation failure from silently
/// discarding the staff member's explanation and chosen reference.
/// </summary>
public sealed record UploadCaseAttachmentDraft(
    Guid ReceiptId,
    Guid OperationId,
    long? ExpectedReceiptVersion,
    Guid? CaseId,
    long? ExpectedCaseVersion,
    string? Reference);

/// <summary>
/// The one decision behind both upload status pages' confirmation: the
/// receipt-scoped case search that feeds the autocomplete, and the explicit
/// staff decision to add uploaded material to a found case.
/// </summary>
public interface IUploadCaseDecision
{
    Task<IReadOnlyList<UploadCaseSuggestion>> SearchForUploadsAsync(
        IReadOnlyList<Guid> receiptIds,
        string term,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UploadCaseSuggestion>> GetSuggestionsForUploadsAsync(
        IReadOnlyList<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    /// <param name="caseId">The case chosen from the suggestions, when script filled it in.</param>
    /// <param name="reference">
    /// The typed case reference, used only when no <paramref name="caseId"/>
    /// arrived (the form works without script); it must resolve to exactly
    /// one case or the decision fails closed.
    /// </param>
    Task<UploadCaseAttachResult> AttachAsync(
        Guid receiptId,
        Guid? caseId,
        string? reference,
        UploadCaseAttachmentInput input,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    Task<UploadCaseAttachmentConfirmation?> PrepareAsync(
        Guid receiptId,
        string? reference,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The confirmation step for a Case the operator chose from the shown
    /// candidates: re-reads the target and renders its exact identity and
    /// versions, so the review dialog repeats what will be written.
    /// </summary>
    Task<UploadCaseAttachmentConfirmation?> PrepareByCaseAsync(
        Guid receiptId,
        Guid caseId,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Attach all completed members together, leaving failed originals
    /// unlinked. Only the identical decision on every member is a replay.
    /// </summary>
    Task<UploadCaseAttachResult> AttachGroupAsync(
        Guid groupId,
        IReadOnlyList<Guid> memberReceiptIds,
        Guid? caseId,
        string? reference,
        Guid operationId,
        IReadOnlyDictionary<Guid, long> expectedReceiptVersions,
        long expectedCaseVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The pages' adapter to <see cref="UploadAttachmentDecision"/>, which owns
/// the decision. This adds what a page shows and nothing else: the stage
/// label on a destination, and the sentence for each outcome, word for word
/// as the page always gave them.
/// </summary>
public sealed class UploadCaseDecision(UploadAttachmentDecision decision) : IUploadCaseDecision
{
    public async Task<IReadOnlyList<UploadCaseSuggestion>> SearchForUploadsAsync(
        IReadOnlyList<Guid> receiptIds,
        string term,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        (await decision.SearchAsync(receiptIds, term, actor, cancellationToken))
            .Select(UploadCaseSuggestion.From)
            .ToArray();

    public async Task<IReadOnlyList<UploadCaseSuggestion>> GetSuggestionsForUploadsAsync(
        IReadOnlyList<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        (await decision.SuggestAsync(receiptIds, actor, cancellationToken))
            .Select(UploadCaseSuggestion.From)
            .ToArray();

    public async Task<UploadCaseAttachmentConfirmation?> PrepareAsync(
        Guid receiptId,
        string? reference,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        Confirmation(await decision.PrepareByReferenceAsync(receiptId, reference, operationId, expectedReceiptVersion, actor, cancellationToken));

    public async Task<UploadCaseAttachmentConfirmation?> PrepareByCaseAsync(
        Guid receiptId,
        Guid caseId,
        Guid operationId,
        long expectedReceiptVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default) =>
        Confirmation(await decision.PrepareByCaseAsync(receiptId, caseId, operationId, expectedReceiptVersion, actor, cancellationToken));

    public async Task<UploadCaseAttachResult> AttachAsync(
        Guid receiptId,
        Guid? caseId,
        string? reference,
        UploadCaseAttachmentInput input,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var outcome = await decision.AttachAsync(
            receiptId,
            caseId,
            new UploadAttachmentInput(input.OperationId, input.ExpectedReceiptVersion, input.ExpectedCaseVersion),
            actor,
            cancellationToken);
        return outcome.Linked
            ? new UploadCaseAttachResult(
                true,
                OperatorLabels.AssociatedWithCase(outcome.CurrentCaseReference, byStaffDecision: true),
                outcome.Destination?.CaseId ?? caseId)
            : new UploadCaseAttachResult(false, Sentence(outcome.Refusal!.Value, outcome.CurrentCaseReference));
    }

    public async Task<UploadCaseAttachResult> AttachGroupAsync(
        Guid groupId,
        IReadOnlyList<Guid> memberReceiptIds,
        Guid? caseId,
        string? reference,
        Guid operationId,
        IReadOnlyDictionary<Guid, long> expectedReceiptVersions,
        long expectedCaseVersion,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        var outcome = await decision.AttachGroupAsync(
            groupId, memberReceiptIds, caseId, operationId, expectedReceiptVersions, expectedCaseVersion, actor, cancellationToken);
        return outcome.Linked
            ? new UploadCaseAttachResult(
                true, OperatorLabels.AssociatedWithCase(outcome.Reference, byStaffDecision: true), caseId)
            : new UploadCaseAttachResult(false, Sentence(outcome.Refusal!.Value));
    }

    private static UploadCaseAttachmentConfirmation? Confirmation(UploadAttachmentTarget? target) =>
        target is null
            ? null
            : new UploadCaseAttachmentConfirmation(
                target.ReceiptId,
                target.Destination.CaseId,
                target.Destination.Reference,
                new UploadCaseAttachmentInput(
                    target.Input.OperationId, target.Input.ExpectedReceiptVersion, target.Input.ExpectedCaseVersion),
                UploadCaseSuggestion.From(target.Destination));

    private static string Sentence(UploadAttachmentRefusal refusal, string? currentCaseReference) => refusal switch
    {
        UploadAttachmentRefusal.ReceiptNotFound => "The uploaded item could not be found. Refresh and try again.",
        UploadAttachmentRefusal.Incomplete => "This confirmation is incomplete. Refresh and choose the case again.",
        UploadAttachmentRefusal.TargetNotChosen => "Review the selected case and confirm the decision.",
        UploadAttachmentRefusal.NoSingleTarget => "No single case matched that reference. Search and choose a case from the suggestions.",
        UploadAttachmentRefusal.AssociatedByAnotherDecision => "This item is already associated with that case by a different decision. Refresh to review it.",
        UploadAttachmentRefusal.ReceiptChanged => "This upload changed after it was reviewed. Refresh and try again.",
        UploadAttachmentRefusal.AssociatedElsewhere => currentCaseReference is { } current
            ? $"This is already associated with case {current}. Open the received item to change that association."
            : "This is already associated with a case. Open the received item to change that association.",
        UploadAttachmentRefusal.DestinationUnavailable => "That case is not currently available for this upload. Search and choose another case.",
        UploadAttachmentRefusal.CaseChanged => "That case changed after it was reviewed. Refresh and choose it again.",
        UploadAttachmentRefusal.CouldNotLink => "The uploaded material could not be added to that case. Refresh and try again.",
        _ => "The uploaded material could not be added to that case. Refresh and try again."
    };

    private static string Sentence(UploadAttachmentGroupRefusal refusal) => refusal switch
    {
        UploadAttachmentGroupRefusal.NothingLeft => "There is nothing left in this submission to add.",
        UploadAttachmentGroupRefusal.Incomplete => "This confirmation is incomplete. Refresh and choose the case again.",
        UploadAttachmentGroupRefusal.TargetNotChosen => "Review the selected case and confirm the decision.",
        UploadAttachmentGroupRefusal.NoSingleTarget => "No single case matched that reference. Search and choose a case from the suggestions.",
        UploadAttachmentGroupRefusal.MemberUnavailable => "A file in this submission is no longer available. Refresh before trying again.",
        UploadAttachmentGroupRefusal.DifferentDecision => "A file in this submission already has a different decision. No further files were added. Refresh to review it.",
        UploadAttachmentGroupRefusal.NothingAdded => "Nothing from this submission could be added to that case.",
        UploadAttachmentGroupRefusal.MemberChanged => "A file in this submission changed after it was reviewed. Refresh to review it.",
        UploadAttachmentGroupRefusal.CaseChanged => "That case changed after it was reviewed. Refresh and choose it again.",
        UploadAttachmentGroupRefusal.MemberNotOffered => "A file in this submission can no longer be added to that case. Refresh to review it.",
        _ => OperatorLabels.AssociationResultUnconfirmed
    };
}
