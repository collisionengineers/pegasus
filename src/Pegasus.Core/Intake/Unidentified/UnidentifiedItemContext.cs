using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Triage;

namespace Pegasus.Core.Intake.Unidentified;

/// <summary>
/// Everything the Unidentified record hosts now that the received-file page is
/// gone (Received file D2): the item, the material it concerns, the registration
/// readings on it, the Image-initiated Case or Triage it already opened, and
/// which of Register images and Open the Triage apply. Every part is read from
/// the port that already owns it; nothing here is a second copy of a rule.
/// A submission-group item has no receipt of its own: its group, and the member
/// receipt a group registration originates from, stand in for it.
/// </summary>
public sealed record UnidentifiedItemContext(
    UnidentifiedItem Item,
    IntakeReceipt? Receipt,
    IReadOnlyList<ImageVrmSuggestion> RegistrationReadings,
    ImageIntakeDetail? ImageIntake,
    TriageSummary? Triage,
    bool CanRegisterImages,
    bool CanOpenTriage,
    IntakeSubmissionGroup? SubmissionGroup = null,
    IntakeReceipt? GroupRegistrationReceipt = null)
{
    /// <summary>
    /// A submission-group item's processed member receipts that exist, in member
    /// ordinal order, each once. Empty for any other item.
    /// </summary>
    public IReadOnlyList<IntakeReceipt> MemberReceipts { get; init; } = [];

    /// <summary>
    /// Every <see cref="MemberReceipts"/> receipt's registration readings, read
    /// once for the group, the non-eligible members' too. Empty for any other item.
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<ImageVrmSuggestion>> MemberReadings { get; init; } =
        GroupImageRegistrationOffers.None.ReadingsByReceipt;

    /// <summary>The Inbox message to open, when the material came by e-mail.</summary>
    public Guid? SourceMessageId => Item.SourceMessageId;

    /// <summary>The original file to open in the viewer.</summary>
    public Guid? SourceAssetId => Item.SourceAssetId ?? (Receipt is null ? null : IntakeFileIdentity.SourceAsset(Receipt)?.Id);

    /// <summary>
    /// The distinct pending plate-reading registrations on this item, in order
    /// of appearance.
    /// </summary>
    public IReadOnlyList<string> PendingPlateRegistrations => RegistrationReadings
        .Where(reading => reading.Outcome == VrmRecognitionOutcomeKind.Suggested
            && reading.Disposition == ImageVrmSuggestionDisposition.Pending
            && !string.IsNullOrWhiteSpace(reading.SuggestedRegistration))
        .Select(reading => reading.SuggestedRegistration!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>The registration the readings suggest, when exactly one pending suggestion agrees.</summary>
    public string? SuggestedRegistration => PendingPlateRegistrations is [var single] ? single : null;

    /// <summary>
    /// Whether the item still offers crop and tag on its photographs: open, and
    /// no Vehicle images record has taken them. Register images hands a
    /// photograph's preparation to the Vehicle images record; while that record
    /// holds the photographs a reopened item offers none, and the store refuses
    /// a fresh change in the item's name.
    /// </summary>
    public bool OffersPreparation => UnidentifiedValidation.IsOpen(Item.State) && ImageIntake is null;

    /// <summary>
    /// The registration readings the item's History lists with its events: a
    /// submission-group item's every member's, in member order, keeping that
    /// order for simultaneous readings; any other item's own.
    /// </summary>
    public IReadOnlyList<ImageVrmSuggestion> HistoryReadings =>
        Item.Origin.Kind == UnidentifiedOriginKind.SubmissionGroup && SubmissionGroup is not null
            ? MemberReceipts.SelectMany(receipt => MemberReadings[receipt.Id]).ToArray()
            : RegistrationReadings;

    /// <summary>
    /// The registration prefilled in Register images (operator, 7 December
    /// 2026: offer, plate first): the one agreeing pending plate reading when
    /// the photographs produced one; null when the photographs produced two or
    /// more conflicting pending readings (kept for staff, never filled from
    /// chat text); and the chat's single registration when the photographs
    /// offered no pending reading.
    /// </summary>
    public string? SuggestedRegistrationWithChat(IReadOnlyList<string>? chatRegistrations)
    {
        var plates = PendingPlateRegistrations;
        if (plates.Count == 1)
        {
            return plates[0];
        }

        if (plates.Count > 1 || chatRegistrations is null)
        {
            return null;
        }

        return chatRegistrations
            .Where(registration => !string.IsNullOrWhiteSpace(registration))
            .Select(registration => registration.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToArray() is [var only] ? only : null;
    }

    /// <summary>
    /// A staff decision on a registration reading names one of this item's
    /// readings; any other is refused. The Unidentified record's Dismiss and the
    /// Automation Actor's dismiss both ask here.
    /// </summary>
    public void RequireReading(Guid readingId)
    {
        if (RegistrationReadings.All(reading => reading.Id != readingId))
        {
            throw new InvalidOperationException("The reading is not on this item.");
        }
    }

    /// <summary>
    /// Dismiss is offered only on a pending, suggested reading of an open
    /// item with a file of its own; a submission-group item has none. The
    /// record's Dismiss, its handler and the Automation Actor's dismiss all
    /// follow this one rule.
    /// </summary>
    public bool OffersDismiss(ImageVrmSuggestion reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return Receipt is not null
            && Item.State == UnidentifiedState.Open
            && reading.Disposition == ImageVrmSuggestionDisposition.Pending
            && reading.Outcome == VrmRecognitionOutcomeKind.Suggested;
    }
}

public sealed class GetUnidentifiedItemContext(
    IUnidentifiedStore store,
    IIntakeReceiptQueries receipts,
    IImageIntakeQueries imageIntakes,
    ITriageQueries triages,
    GetIntakeOfferedActions offers,
    IIntakeSubmissionGroupStore submissionGroups)
{
    private readonly IUnidentifiedStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IIntakeReceiptQueries _receipts = receipts ?? throw new ArgumentNullException(nameof(receipts));
    private readonly IImageIntakeQueries _imageIntakes = imageIntakes ?? throw new ArgumentNullException(nameof(imageIntakes));
    private readonly ITriageQueries _triages = triages ?? throw new ArgumentNullException(nameof(triages));
    private readonly GetIntakeOfferedActions _offers = offers ?? throw new ArgumentNullException(nameof(offers));
    private readonly IIntakeSubmissionGroupStore _submissionGroups =
        submissionGroups ?? throw new ArgumentNullException(nameof(submissionGroups));

    public async Task<UnidentifiedItemContext?> ExecuteAsync(
        ActionActor actor,
        Guid unidentifiedItemId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (unidentifiedItemId == Guid.Empty)
        {
            throw new ArgumentException("An Unidentified item identifier is required.", nameof(unidentifiedItemId));
        }

        var item = await _store.GetAsync(unidentifiedItemId, cancellationToken);
        if (item is null)
        {
            return null;
        }

        if (item.Origin.Kind == UnidentifiedOriginKind.SubmissionGroup)
        {
            return await GroupContextAsync(actor, item, cancellationToken);
        }

        var receipt = await _receipts.GetAsync(item.Origin.Id, cancellationToken);
        if (receipt is null)
        {
            return new(item, null, [], null, null, CanRegisterImages: false, CanOpenTriage: false);
        }

        var imageIntake = await _imageIntakes.GetByOriginReceiptAsync(receipt.Id, cancellationToken);
        var triage = await _triages.GetByOriginReceiptAsync(receipt.Id, cancellationToken);
        // The receipt's offers are one owner's answer; an open item adds only
        // that it is still open.
        var offered = await _offers.ExecuteAsync(actor, receipt, cancellationToken);
        var open = item.State == UnidentifiedState.Open;
        return new(
            item,
            receipt,
            offered.RegistrationReadings,
            imageIntake,
            triage,
            CanRegisterImages: open && offered.CanRegisterImages,
            CanOpenTriage: open && offered.CanOpenTriage);
    }

    // The group registers as one Image intake, originating from its
    // lowest-ordinal member the receipt offer would let register. It is offered
    // only once every member has been processed and the upload is not
    // discarded, while no member has reached a Case or an Image intake: the
    // group goes to one destination, once any split has left it.
    private async Task<UnidentifiedItemContext> GroupContextAsync(
        ActionActor actor,
        UnidentifiedItem item,
        CancellationToken cancellationToken)
    {
        var group = await _submissionGroups.GetAsync(item.Origin.Id, cancellationToken);
        if (group is null)
        {
            return new(item, null, [], null, null, CanRegisterImages: false, CanOpenTriage: false);
        }

        var complete = group.Discard is null
            && group.Members.Count > 0
            && group.Members.Count == group.ExpectedMemberCount;
        var members = group.Members.OrderBy(member => member.Ordinal).ToArray();
        var memberReceipts = await _receipts.GetManyAsync(
            members.Select(member => member.ProcessedReceiptId).OfType<Guid>().Distinct().ToArray(),
            cancellationToken);
        var receiptsById = memberReceipts.ToDictionary(receipt => receipt.Id);
        var registration = await _offers.ExecuteForGroupAsync(actor, memberReceipts, cancellationToken);
        var offersById = memberReceipts
            .Zip(registration.Members, (receipt, offered) => (receipt.Id, offered))
            .ToDictionary(pair => pair.Id, pair => pair.offered);
        var imageIntake = registration.ImageIntake;

        var readings = new List<ImageVrmSuggestion>();
        IntakeReceipt? registrationReceipt = null;
        var undecided = true;
        foreach (var member in members)
        {
            if (member.ProcessedReceiptId is not { } receiptId
                || !receiptsById.TryGetValue(receiptId, out var receipt))
            {
                complete = false;
                continue;
            }

            if (receipt.CurrentCaseId is not null || receipt.Decision == IntakeDecision.ImageIntakeRegistered)
            {
                undecided = false;
            }

            var offered = offersById[receipt.Id];
            readings.AddRange(offered.RegistrationReadings);
            if (offered.CanRegisterImages)
            {
                registrationReceipt ??= receipt;
            }
        }

        var canRegister = item.State == UnidentifiedState.Open
            && complete
            && undecided
            && imageIntake is null
            && registrationReceipt is not null;
        return new(
            item,
            null,
            readings,
            imageIntake,
            null,
            CanRegisterImages: canRegister,
            CanOpenTriage: false,
            group,
            canRegister ? registrationReceipt : null)
        {
            MemberReceipts = memberReceipts,
            MemberReadings = registration.ReadingsByReceipt,
        };
    }
}
