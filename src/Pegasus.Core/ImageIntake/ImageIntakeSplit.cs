using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// Splits chosen pictures off a Vehicle images record or an open Unidentified
/// item into a new Vehicle images record under
/// <paramref name="NormalizedVehicleRegistration"/>. Each picture is named by
/// the retained asset its record shows. A record is guarded by
/// <see cref="ExpectedVersion"/> and its edit scope, as a corrected
/// registration is; an Unidentified item, whose version a split leaves alone,
/// by its edit scope.
/// </summary>
public sealed record SplitImageIntakeRequest(
    IntakeRecord Source,
    IReadOnlyList<Guid> AssetIds,
    string NormalizedVehicleRegistration,
    ActionActor Actor,
    string OperationKey,
    string Reason)
{
    public long ExpectedVersion { get; init; }

    public string EditLeaseToken { get; init; } = string.Empty;
}

public sealed record SplitImageIntakeOutcome(ImageIntakeRecord Record, bool IsReplay);

public interface IImageIntakeSplitStore
{
    /// <summary>The record an earlier split under this key made, or null; a key used with other details is refused.</summary>
    Task<ImageIntakeRecord?> ProbeSplitReplayAsync(SplitImageIntakeRequest request, CancellationToken cancellationToken);

    Task<SplitImageIntakeOutcome> SplitAsync(SplitImageIntakeRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Staff or the Automation split a set of pictures that shows two vehicles.
/// The store makes the new record and moves the pictures in one transaction;
/// its folder is then queued and pairing runs on its registration. Either
/// failing afterwards is retried by its own reconciliation.
/// </summary>
public sealed class SplitImageIntake(
    IImageIntakeSplitStore store,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher,
    IImageIntakeCasePairing pairing)
{
    public Task<ImageIntakeRecord?> FindReplayAsync(
        SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        ImageIntakeSplitRules.Validate(request);
        return store.ProbeSplitReplayAsync(request, cancellationToken);
    }

    public async Task<SplitImageIntakeOutcome> ExecuteAsync(
        SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        ImageIntakeSplitRules.Validate(request);
        var outcome = await store.SplitAsync(request, cancellationToken);
        if (outcome.IsReplay)
        {
            return outcome;
        }

        if (outcome.Record.PendingExternalWorkId is { } workItemId)
        {
            await committedExternalWorkPublisher.PublishAsync(workItemId, cancellationToken);
        }
        await pairing.PairRegisteredReceiptAsync(outcome.Record.Origin.ReceiptId, cancellationToken);
        return outcome;
    }
}

/// <summary>How a picture reached the receipt that holds it.</summary>
public enum ImageArrival
{
    /// <summary>Inside a PDF or a Word file.</summary>
    InDocument,

    /// <summary>The received file is itself the picture.</summary>
    ReceivedFile,

    /// <summary>Attached to an e-mail or placed in its text: a file of its own.</summary>
    InEmail
}

/// <summary>What may be split, for the pages, the connector and the store alike.</summary>
public static class ImageIntakeSplitRules
{
    /// <summary>
    /// The longest reason: the History line it ends also names the other
    /// record, and both fit the line's 500 characters.
    /// </summary>
    public const int MaximumReasonLength = 440;

    public const string NotOffered = "Images cannot be split from this record.";
    public const string NothingSelected = "Select the images to split.";
    public const string NothingLeft = "At least one image must stay on the record.";

    public static void Validate(SplitImageIntakeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source, nameof(request));
        ArgumentNullException.ThrowIfNull(request.AssetIds, nameof(request));
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.AssetIds.Count == 0 || request.AssetIds.Contains(Guid.Empty))
        {
            throw new ArgumentException(NothingSelected);
        }

        ImageIntakeLifecycleRules.ValidateNormalizedRegistration(request.NormalizedVehicleRegistration);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new ArgumentException("A reason is required.");
        }
        if (request.Reason.Trim().Length > MaximumReasonLength)
        {
            throw new ArgumentException($"A reason can have at most {MaximumReasonLength} characters.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
    }

    /// <summary>
    /// How <paramref name="image"/> reached its receipt, judged over every copy
    /// of it there: one that also came as a file of its own is that file.
    /// </summary>
    public static ImageArrival ArrivalOf(IEnumerable<IntakeAssetRecord> receiptAssets, IntakeAssetRecord image)
    {
        ArgumentNullException.ThrowIfNull(receiptAssets);
        ArgumentNullException.ThrowIfNull(image);
        var kinds = CopiesOf(receiptAssets, image.ContentHash).Select(asset => asset.Kind).ToHashSet();
        return kinds.Contains(IntakeAssetKind.Source) ? ImageArrival.ReceivedFile
            : kinds.Contains(IntakeAssetKind.Attachment) || kinds.Contains(IntakeAssetKind.InlineImage) ? ImageArrival.InEmail
            : ImageArrival.InDocument;
    }

    /// <summary>Every copy of one picture on its receipt. They leave together.</summary>
    public static IEnumerable<IntakeAssetRecord> CopiesOf(IEnumerable<IntakeAssetRecord> receiptAssets, string contentHash) =>
        receiptAssets.Where(asset => InstructionEvidenceImages.IsImage(asset.MediaType)
            && string.Equals(asset.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether one picture may leave. A picture inside a PDF or a Word file
    /// stays with its document. A record keeps the file it was registered from,
    /// so that file, when it is itself the picture, stays; an e-mail stays
    /// whichever of its pictures leave.
    /// </summary>
    public static bool CanLeave(ImageArrival arrival, Guid receiptId, Guid? recordOriginReceiptId) =>
        arrival switch
        {
            ImageArrival.InEmail => true,
            ImageArrival.ReceivedFile => receiptId != recordOriginReceiptId,
            _ => false
        };

    /// <summary>
    /// The pictures, by asset, that may leave a Vehicle images record: while it
    /// holds more than one, awaits its Case, none is linked and its folder is
    /// stored.
    /// </summary>
    public static IReadOnlySet<Guid> SplittableImages(
        ImageIntakeDetail detail, IReadOnlyList<ImageIntakeImage> images)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(images);
        return images.Count < 2
            || !ImageIntakeLifecycleRules.IsAwaitingInstruction(detail.State)
            || detail.AssociatedCaseId is not null
            || !IntakeChannelPolicy.IsStaffSortable(detail.Record.Origin.SourceIdentity)
            || detail.Custody is not (null or ImageCustodyState.Confirmed)
                ? new HashSet<Guid>()
                : images.Where(image => CanLeave(image.Arrival, image.ReceiptId, detail.Record.Origin.ReceiptId))
                    .Select(image => image.AssetId)
                    .OfType<Guid>()
                    .ToHashSet();
    }

    /// <summary>
    /// The pictures, by asset, that may leave an Unidentified item that offers
    /// Register images, while it holds more than one.
    /// </summary>
    public static IReadOnlySet<Guid> SplittableImages(UnidentifiedItemContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        IReadOnlyList<IntakeReceipt> receipts = context.Receipt is { } own ? [own] : context.MemberReceipts;
        var pictures = receipts
            .SelectMany(receipt => InstructionEvidenceImages.Select(receipt.AssetRecords)
                .Select(image => (Receipt: receipt, Image: image)))
            .ToArray();
        return !context.CanRegisterImages || pictures.Length < 2
            ? new HashSet<Guid>()
            : pictures.Where(picture => ImageIntakeLifecycleRules.IsImageRegistrationEligible(picture.Receipt)
                    && CanLeave(ArrivalOf(picture.Receipt.AssetRecords, picture.Image), picture.Receipt.Id, recordOriginReceiptId: null))
                .Select(picture => picture.Image.Id)
                .ToHashSet();
    }
}
