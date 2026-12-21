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
}

/// <summary>
/// What the confirmation surface shows for one uploaded file, from the
/// outcome <see cref="UploadOutcomeFactsQueries"/> decides: the words, the
/// addresses and the stage label are the page's, and the decision is Core's.
/// Every act it offers routes to the existing page that performs it (the
/// upload surface's own attach decision, <c>/Cases/Create</c> for a new
/// Instruction-initiated case, <c>/VehicleImages/{id}</c> and
/// <c>/Unidentified/{id}</c> for their own existing surfaces) rather than
/// re-implementing any of those mutations.
/// </summary>
public sealed class UploadOutcomeQueries(
    IImageIntakeQueries imageIntakeQueries,
    IUnidentifiedStore unidentifiedStore,
    IIntakeAssociationDestinationQueries destinations,
    IIntakeSubmissionGroupStore submissionGroups) : IUploadOutcomeQueries
{
    private readonly UploadOutcomeFactsQueries facts = new(imageIntakeQueries, unidentifiedStore, destinations, submissionGroups);

    public async Task<UploadOutcomeView> BuildAsync(
        QueuedIntakeStatus status,
        IntakeReceipt? receipt,
        Guid? submissionGroupId,
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        return View(await facts.BuildAsync(status, receipt, submissionGroupId, actor, cancellationToken));
    }

    private static UploadOutcomeView View(UploadOutcomeFacts facts) => facts.Fact switch
    {
        UploadOutcomeFact.Working => facts.Working switch
        {
            UploadWorkingReason.Received => new(
                UploadOutcomeKind.Working,
                "Received",
                "The file is safely received and waiting for background processing.",
                null,
                null),
            UploadWorkingReason.Processing or UploadWorkingReason.RecordBehind => new(
                UploadOutcomeKind.Working,
                "Processing",
                "The file is being processed.",
                null,
                null),
            _ => new(
                UploadOutcomeKind.Working,
                "Processing",
                "The submission is being processed.",
                null,
                null),
        },

        UploadOutcomeFact.Failed => new(
            UploadOutcomeKind.Failed,
            "Failed",
            OperatorLabels.IntakeFailure(facts.FailureCode) + ".",
            null,
            null),

        UploadOutcomeFact.Attached => new(
            UploadOutcomeKind.Attached,
            "Associated with a case",
            OperatorLabels.AssociatedWithCase(facts.CaseReference, facts.AssociatedByStaffDecision ?? false),
            new("Open case", $"/Cases/{facts.CaseId:D}"),
            null),

        UploadOutcomeFact.ImageCaseRegistered => ImageRecord(facts),

        UploadOutcomeFact.Resolved => Resolved(facts),

        UploadOutcomeFact.NeedsReview => new(
            UploadOutcomeKind.NeedsReview,
            "Needs review",
            "This could not be matched automatically and needs a staff decision.",
            new("Review", $"/Unidentified/{facts.Unidentified!.Id:D}"),
            null,
            Attach(facts),
            UnidentifiedItemId: facts.Unidentified.Id),

        UploadOutcomeFact.PossibleMatch => facts.PossibleMatch == UploadPossibleMatchReason.Ambiguous
            ? new(
                UploadOutcomeKind.PossibleMatch,
                "Possible matching cases found",
                "More than one case could match this. Review the candidates and choose where it belongs.",
                null,
                null,
                Attach(facts))
            : new(
                UploadOutcomeKind.PossibleMatch,
                "Choose a case destination",
                "Choose a case destination. Select a viable existing case and confirm it, or search for a different existing case.",
                null,
                null,
                Attach(facts)),

        UploadOutcomeFact.ReadyToCreate => facts.ReadyToCreate == UploadReadyToCreateReason.NoViableCase
            ? new(
                UploadOutcomeKind.ReadyToCreate,
                "Choose a case destination",
                "Choose a case destination. No viable existing case was found, so you can create a new case from the extracted details.",
                new("Create a new case", $"/Cases/Create?receiptId={facts.Receipt!.Id:D}"),
                null,
                Attach(facts))
            : new(
                UploadOutcomeKind.ReadyToCreate,
                "No matching case found",
                "No existing case matched this. Create one from what was uploaded.",
                new("Create a case", $"/Cases/Create?receiptId={facts.Receipt!.Id:D}"),
                null,
                Attach(facts)),

        _ => new(
            UploadOutcomeKind.CannotBecomeCase,
            "Could not become a case",
            OperatorLabels.IntakeCannotBecomeCaseReason(facts.Receipt!.Decision),
            new("Open file", $"/Received/{facts.Receipt.Id:D}/Source"),
            null),
    };

    private static UploadOutcomeView ImageRecord(UploadOutcomeFacts facts)
    {
        var detail = facts.ImageIntake!;
        var reference = detail.Record.ImageIntakeReference;
        return new(
            UploadOutcomeKind.ImageCaseRegistered,
            "Registered as a new vehicle-image case",
            detail.State == ImageInitiatedCaseState.AwaitingInstruction
                ? $"This was registered as a new vehicle-image case, {reference}. A staff member can explicitly add it to an existing case."
                : $"This was registered as a new vehicle-image case, {reference}.",
            new("View", $"/VehicleImages/{detail.Record.Id:D}"),
            null,
            Attach(facts),
            Record: new UploadOutcomeRecord(
                reference,
                OperatorLabels.Upload.ImageIntakeState(detail.State),
                $"/VehicleImages/{detail.Record.Id:D}"));
    }

    private static UploadOutcomeView Resolved(UploadOutcomeFacts facts)
    {
        var unidentified = facts.Unidentified!;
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

    /// <summary>The attach decision where it is open, with its suggested destinations as the page shows them.</summary>
    private static UploadOutcomeAttach? Attach(UploadOutcomeFacts facts) =>
        facts.OffersAttach
            ? new UploadOutcomeAttach(
                facts.AttachReceiptId!.Value,
                facts.AttachReceiptVersion,
                facts.Suggestions?.Select(UploadCaseSuggestion.From).ToArray())
            : null;
}
