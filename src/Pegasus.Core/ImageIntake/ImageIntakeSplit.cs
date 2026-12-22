using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Core.ImageIntake;

/// <summary>
/// Splits chosen pictures off a Vehicle images record or an open Unidentified
/// item into a new Vehicle images record under
/// <paramref name="NormalizedVehicleRegistration"/>. Each picture is named by
/// the receipt it arrived as. A record is guarded by
/// <see cref="ExpectedVersion"/> and its edit scope, as a corrected
/// registration is; an Unidentified item has neither.
/// </summary>
public sealed record SplitImageIntakeRequest(
    IntakeRecord Source,
    IReadOnlyList<Guid> ReceiptIds,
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
        ArgumentNullException.ThrowIfNull(request.ReceiptIds, nameof(request));
        ArgumentNullException.ThrowIfNull(request.Actor, nameof(request));
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        if (request.ReceiptIds.Count == 0 || request.ReceiptIds.Contains(Guid.Empty))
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
    /// A received file that is itself one picture. The pictures inside one
    /// e-mail or one PDF share their receipt and stay together.
    /// </summary>
    public static bool IsOnePicture(IEnumerable<IntakeAssetRecord> receiptAssets) =>
        InstructionEvidenceImages.Select(receiptAssets) is [{ Kind: IntakeAssetKind.Source }];

    /// <summary>
    /// The receipts whose picture may leave a Vehicle images record: its own
    /// single-picture files but the one it was registered from, while it awaits
    /// its Case, none is linked and its folder is stored.
    /// </summary>
    public static IReadOnlySet<Guid> SplittableReceipts(
        ImageIntakeDetail detail, IReadOnlyList<ImageIntakeImage> images)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(images);
        return !ImageIntakeLifecycleRules.IsAwaitingInstruction(detail.State)
            || detail.Record.SubmissionGroupId is null
            || detail.AssociatedCaseId is not null
            || !IntakeChannelPolicy.IsStaffSortable(detail.Record.Origin.SourceIdentity)
            || detail.Custody is not (null or ImageCustodyState.Confirmed)
                ? new HashSet<Guid>()
                : images.GroupBy(image => image.ReceiptId)
                    .Where(receipt => receipt.Key != detail.Record.Origin.ReceiptId
                        && receipt.ToArray() is [{ IsReceivedFile: true }])
                    .Select(receipt => receipt.Key)
                    .ToHashSet();
    }

    /// <summary>
    /// The receipts whose picture may leave an Unidentified item: the
    /// single-picture files of a set that offers Register images, while the
    /// set holds more than one picture.
    /// </summary>
    public static IReadOnlySet<Guid> SplittableReceipts(UnidentifiedItemContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.CanRegisterImages || context.SubmissionGroup is null
            || context.MemberReceipts.Count(receipt =>
                InstructionEvidenceImages.HasSelectedPhotographs(receipt)) < 2)
        {
            return new HashSet<Guid>();
        }

        return context.MemberReceipts
            .Where(receipt => IsOnePicture(receipt.AssetRecords)
                && ImageIntakeLifecycleRules.IsImageRegistrationEligible(receipt))
            .Select(receipt => receipt.Id)
            .ToHashSet();
    }
}
