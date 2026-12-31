using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.ImageIntake;

[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
public sealed class DetailsModel(
    IVrmSuggestionStore vrmSuggestionStore,
    IImageIntakeCaseCandidates imageIntakeCaseCandidates,
    IImageIntakeStore imageIntakeStore,
    CorrectImageIntakeRegistration correctRegistration,
    SplitImageIntake splitImages,
    IGetIntake getIntake,
    ITriageQueries triageQueries,
    RecordEditSession editSession,
    IIntakeRecordTimelineStore timeline,
    GetIntakeRecordCorrespondence correspondence,
    ILogger<IntakeRecordPageModel> recordLogger,
    IStaffAccountQueries staffAccounts,
    IGetPreCaseImagePreparations getPreparations,
    Pegasus.Core.Documents.IReadImageTagVocabulary tagVocabulary,
    Pegasus.Core.PhotoCapture.IPhotoCaptureQueries? photoCaptureQueries = null,
    IImageIntakeSourceReads? sourceReads = null,
    Pegasus.Web.WhatsApp.WhatsAppBridgeSettings? whatsAppBridge = null) : IntakeRecordPageModel(timeline, correspondence, recordLogger, staffAccounts, editSession)
{
    protected override IntakeRecord Owner(Guid id) => IntakeRecord.VehicleImages(id);

    public ImageIntakeDetail Detail { get; private set; } = null!;

    /// <summary>Whether the chat reads are composed here: the reader's token is configured.</summary>
    public override bool WhatsAppConfigured => whatsAppBridge?.IsConfigured == true && sourceReads is not null;

    /// <summary>
    /// The photo links whose photos made this record: read only when
    /// the record came from the Photo link channel, for its source card.
    /// </summary>
    public IReadOnlyList<Pegasus.Core.PhotoCapture.CasePhotoCaptureStory> PhotoCaptures { get; private set; } = [];

    /// <summary>Each image's recorded crop and tags, by its asset (pre-Case crop and tag, v26).</summary>
    public IReadOnlyDictionary<Guid, PreCaseImagePreparation> Preparations { get; private set; } =
        new Dictionary<Guid, PreCaseImagePreparation>();

    /// <summary>The tag vocabulary the viewer's Tag select offers.</summary>
    public IReadOnlyList<Pegasus.Core.Documents.ImageTag> ImageTags { get; private set; } = [];

    /// <summary>Whether the staff photo-capture pages exist; the photo count links to them only then.</summary>
    public bool PhotoCaptureEnabled => Pegasus.Web.Presentation.ShellRail.PhotoCaptureEnabled(
        HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>());

    /// <summary>The Inbox message the images came in, when they came by e-mail (Open message).</summary>
    public Guid? SourceMessageId => Detail.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.Mailbox
        ? Mail?.RetainedMessageId
        : null;

    /// <summary>
    /// Each receipt represented by the image record: its origin first, then
    /// the selected photographs' receipts. This keeps every original retained
    /// file visible alongside its selected photograph.
    /// </summary>
    public IReadOnlyList<IntakeReceipt> RetainedReceipts { get; private set; } = [];

    /// <summary>The image record's origin receipt, when it remains available to this operator.</summary>
    public IntakeReceipt? SourceReceipt => RetainedReceipts.FirstOrDefault(receipt =>
        receipt.Id == Detail.Record.Origin.ReceiptId);

    public IntakeAssetRecord? SourceAsset => SourceReceipt is { } receipt
        ? IntakeFileIdentity.SourceAsset(receipt)
        : null;

    public ImageIntakeSourceView SourceSummary
    {
        get
        {
            var original = SourceAsset;
            return new(Detail.Record.Origin.SourceIdentity.Channel, Source, original?.FileName,
                original?.CustodyState ?? IncomingArtifactCustodyState.Unknown,
                PhotoCaptures, PhotoCaptures.Count > 1 && PhotoCaptureEnabled);
        }
    }

    public bool IsSourceStored => SourceAsset?.CustodyState == IncomingArtifactCustodyState.Confirmed;

    /// <summary>
    /// Originals for every represented receipt, plus non-image e-mail
    /// attachments such as a PDF submitted with selected photographs, less
    /// every image the Images gallery already shows: the list holds only what
    /// the gallery does not, and is empty when it shows everything.
    /// </summary>
    public IReadOnlyList<RetainedIntakeFile> RetainedFiles => RetainedReceipts
        .SelectMany(receipt => IntakeFileIdentity.Ordered(receipt)
            .Where(asset => (asset.Kind == IntakeAssetKind.Source
                    || (receipt.SourceIdentity.Channel is IntakeSourceChannel.Mailbox or IntakeSourceChannel.ManualUpload
                        && asset.Kind == IntakeAssetKind.Attachment
                        && !InstructionEvidenceImages.IsImage(asset.MediaType)))
                && !InGallery(receipt.Id, asset))
            .Select(asset => new RetainedIntakeFile(
                receipt.Id,
                asset,
                asset.Kind == IntakeAssetKind.Source)))
        .ToArray();

    /// <summary>Whether an image file is one the gallery shows: its own asset, or its receipt's source where the gallery names no asset.</summary>
    private bool InGallery(Guid receiptId, IntakeAssetRecord asset) =>
        InstructionEvidenceImages.IsImage(asset.MediaType)
        && Images.Any(image => image.ReceiptId == receiptId
            && (image.AssetId == asset.Id || (image.AssetId is null && asset.Kind == IntakeAssetKind.Source)));

    /// <summary>Open file: the retained original through the kept source route, never the receipt page.</summary>
    public string? OpenFileHref => IsSourceStored
        ? $"/Received/{Detail.Record.Origin.ReceiptId:D}/Source"
        : null;

    /// <summary>Add to an existing case: the Cases list's Unassigned Images attach owns the decision.</summary>
    public string AddToCaseHref => $"/Cases?tab=unassigned&selected={Detail.Record.Id:D}";

    public override Guid RecordId => Detail.Record.Id;
    public override string RecordReference => Detail.Record.ImageIntakeReference;
    public override int FileCount => Images.Count + RetainedFiles.Count;
    public override bool IsOpen => Detail.State == ImageInitiatedCaseState.AwaitingInstruction;

    public IReadOnlyList<ImageIntakeImage> Images { get; private set; } = [];

    /// <summary>The pictures, by asset, Split images offers.</summary>
    public IReadOnlySet<Guid> SplittableImages => ImageIntakeSplitRules.SplittableImages(Detail, Images);

    public IReadOnlyList<ImageIntakeCaseCandidate> AssociationCandidates { get; private set; } = [];

    public IReadOnlyList<Principal> PrincipalOptions { get; private set; } = [];

    /// <summary>
    /// Why automatic association leaves this record to staff, from the same
    /// Core policy the pairing applies; null when there is nothing to explain.
    /// </summary>
    public ImageIntakeAutomationWithheld? AutomationWithheld { get; private set; }

    /// <summary>
    /// The Triage opened from this record's origin receipt, if any — the same
    /// receipt-keyed lookup <c>Pegasus.Web.Pages.Intake.DetailsModel</c> uses
    /// (<see cref="ITriageQueries.GetByOriginReceiptAsync"/>), so this page can
    /// link straight to the disposition/assignment controls that already live
    /// on the Triage page.
    /// </summary>
    public TriageSummary? Triage { get; private set; }

    protected override EditScopeKind EditKind => EditScopeKind.ImageIntake;

    protected override long EditVersion => Detail.LifecycleVersion;

    /// <summary>What a save says when the record changed underneath it.</summary>
    private static string ChangedWhileWorking =>
        RecordEditSession.Changed(EditScopeKind.ImageIntake);

    public override async Task<IActionResult> OnGetAsync(Guid id, CancellationToken cancellationToken)
    {
        var detail = await imageIntakeStore.GetAsync(id, cancellationToken);
        if (detail is null)
        {
            return NotFound();
        }

        Detail = detail;
        var hasActor = TryGetActor(out var actor);
        // The reads below are independent of one another, so they run side by
        // side; the receipts, preparations and tags start once the images are in.
        using var reads = new BoundedReads(cancellationToken);
        var imagesRead = reads.Start(token => imageIntakeStore.ListImagesAsync(id, token));
        var editRead = StartEditRead(reads, id, actor);
        var notesRead = reads.Start(token => ReadNotesAsync(id, token));
        var historyRead = reads.Start(async token =>
        {
            var readings = await vrmSuggestionStore.ListForReceiptAsync(detail.Record.Origin.ReceiptId, token);
            return await ReadHistoryAsync(id, readings, token);
        });
        var candidatesRead = detail.AssociatedCaseId is null
            ? reads.Start(token => imageIntakeCaseCandidates.FindEligibleByRegistrationAsync(
                detail.Record.NormalizedVehicleRegistration, token))
            : null;
        var triageRead = reads.Start(token => triageQueries.GetByOriginReceiptAsync(
            detail.Record.Origin.ReceiptId, token));
        var photoCapturesRead = photoCaptureQueries is not null
            && detail.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.PhotoCapture
                ? reads.Start(token => photoCaptureQueries.ListForImageIntakeAsync(id, token))
                : null;
        var sourceMessageRead = hasActor && detail.Record.Origin.SourceIdentity.Channel
            is IntakeSourceChannel.Mailbox or IntakeSourceChannel.ManualUpload
            ? reads.Start(token => ReadMailAsync(actor!, id, token))
            : null;
        var images = await imagesRead;
        // What only an edit offers is read only for one.
        await ApplyEditReadAsync(editRead, id, actor, cancellationToken);
        var principalsRead = IsEditing
            ? reads.Start(token => imageIntakeStore.ListActivePrincipalsAsync(token))
            : null;
        var receiptIds = images.Select(image => image.ReceiptId).Distinct().ToList();
        if (!receiptIds.Contains(detail.Record.Origin.ReceiptId))
        {
            receiptIds.Insert(0, detail.Record.Origin.ReceiptId);
        }
        var receiptsRead = hasActor
            ? reads.Start(token => getIntake.ExecuteManyAsync(receiptIds, actor!, token))
            : null;
        var preparationsRead = hasActor
            ? reads.Start(token => getPreparations.ExecuteAsync(
                actor!,
                images.Where(image => image.AssetId is not null).Select(image => image.AssetId!.Value).ToArray(),
                token))
            : null;
        var tagsRead = IsEditing && images.Count > 0
            ? reads.Start(token => tagVocabulary.ListAsync(token))
            : null;
        var receipts = receiptsRead is null ? [] : await receiptsRead;
        var imageSourceRead = WhatsAppConfigured && receiptsRead is not null
            && detail.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp
            ? reads.Start(token => ReadSourceAsync(sourceReads!, id, receipts
                .Where(receipt => receipt.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp)
                .Select(receipt => receipt.SourceIdentity.ExternalReceiptToken).ToArray(), token))
            : null;
        await FinishReadsAsync(reads, notesRead, historyRead);

        Images = images;
        RetainedReceipts = receipts;
        if (preparationsRead is not null)
        {
            Preparations = await preparationsRead;
        }
        if (tagsRead is not null)
        {
            ImageTags = await tagsRead;
        }
        AssociationCandidates = candidatesRead is null ? [] : await candidatesRead;
        if (principalsRead is not null)
        {
            PrincipalOptions = await principalsRead;
        }

        AutomationWithheld = detail.State == ImageInitiatedCaseState.AwaitingInstruction
            ? ImageIntakeCasePairing.ExplainWithheld(
                AssociationCandidates,
                detail.Record.NormalizedVehicleRegistration,
                detail.Record.PrincipalId,
                detail.GroupExpectedMemberCount,
                detail.DeclaredIncidentDate)
            : null;
        Triage = await triageRead;
        if (sourceMessageRead is not null)
        {
            (Mail, MailFailed) = await sourceMessageRead;
        }
        if (photoCapturesRead is not null)
        {
            PhotoCaptures = await photoCapturesRead;
        }
        if (imageSourceRead is not null)
        {
            (Source, ChatFailed) = await imageSourceRead;
        }
        else if (detail.Record.Origin.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp)
        {
            ChatFailed = true;
        }

        return Page();
    }

    public static string CustodyLabel(IncomingArtifactCustodyState state) => state switch
    {
        IncomingArtifactCustodyState.Pending => "Storing",
        IncomingArtifactCustodyState.Confirmed => "Stored",
        IncomingArtifactCustodyState.Unknown => "Storage status unknown",
        IncomingArtifactCustodyState.Failed => "Storage failed",
        _ => OperatorLabels.Humanise(state.ToString())
    };

    public async Task<IActionResult> OnPostPrincipalAsync(
        Guid id,
        Guid? principalId,
        long expectedVersion,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!ModelState.IsValid)
        {
            return await OnGetAsync(id, cancellationToken);
        }

        try
        {
            await imageIntakeStore.SetPrincipalAsync(
                new(id, principalId, actor, expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("principalId", RefusalText.WithoutParameterTail(exception));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditSession.HeldMessageAsync(EditKind, id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                RecordEditSession.Expired);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostCorrectRegistrationAsync(
        Guid id,
        string? registration,
        long expectedVersion,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await correctRegistration.ExecuteAsync(
                new(id, ImageIntakeLifecycleRules.NormalizeRegistrationInput(registration), actor, expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("registration", RefusalText.WithoutParameterTail(exception));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(string.Empty, ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditSession.HeldMessageAsync(EditKind, id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                RecordEditSession.Expired);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(string.Empty, ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }

    /// <summary>Split images: the ticked pictures become a Vehicle images record under the registration typed.</summary>
    public async Task<IActionResult> OnPostSplitImagesAsync(
        Guid id,
        long expectedVersion,
        Guid[] assetIds,
        string? vehicleRegistration,
        string? reason,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        string refusal;
        try
        {
            var split = await splitImages.ExecuteAsync(
                new(IntakeRecord.VehicleImages(id), assetIds,
                    ImageIntakeLifecycleRules.NormalizeRegistrationInput(vehicleRegistration), actor,
                    $"image-intake-split:{id:N}:{expectedVersion}", reason ?? string.Empty)
                {
                    ExpectedVersion = expectedVersion,
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            TempData["Confirmation"] = OperatorLabels.RegisterImages.Registered(split.Record.ImageIntakeReference);
            return RedirectToPage(new { id });
        }
        catch (EditScopeConflictException)
        {
            refusal = await EditSession.HeldMessageAsync(EditKind, id, actor, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            refusal = RecordEditSession.Expired;
        }
        catch (Exception exception) when (exception is DbUpdateConcurrencyException
            or EditScopeVersionConflictException or ImageIntakeOperationConflictException)
        {
            refusal = ChangedWhileWorking;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            refusal = RefusalText.WithoutParameterTail(exception);
        }

        ModelState.AddModelError(string.Empty, refusal);
        return await OnGetAsync(id, cancellationToken);
    }

    public async Task<IActionResult> OnPostCloseAsync(
        Guid id,
        long expectedVersion,
        string reason,
        string editLeaseToken,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await imageIntakeStore.CloseAsync(
                new(
                    id,
                    actor,
                    $"image-intake-staff-close:{id:N}:{expectedVersion}",
                    reason,
                    expectedVersion)
                {
                    EditLeaseToken = editLeaseToken
                },
                cancellationToken);
            return RedirectToPage(new { id });
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError("reason", RefusalText.WithoutParameterTail(exception));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                await EditSession.HeldMessageAsync(EditKind, id, actor, cancellationToken));
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeExpiredException)
        {
            ModelState.AddModelError(
                string.Empty,
                RecordEditSession.Expired);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (EditScopeVersionConflictException)
        {
            ModelState.AddModelError(
                string.Empty,
                ChangedWhileWorking);
            return await OnGetAsync(id, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return await OnGetAsync(id, cancellationToken);
        }
    }
}
