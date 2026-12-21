using Pegasus.Core.Identity;

namespace Pegasus.Core.Intake;

public sealed record UploadImageOffer(Guid FilingId, Guid CaseId, string Reference, long CaseVersion,
    bool IsTriage, string FileName, Guid StagedReceiptId, Guid? IntakeAssetId, bool Overridden);

public sealed record UploadImageOverride(
    Guid SurfaceId, bool Group, Guid FilingId, string EditLeaseToken);

/// <summary>A decision belongs to one picture on one manual Upload surface.</summary>
public interface IUploadImageReview
{
    Task<IReadOnlyList<UploadImageOffer>> ListAsync(
        Guid surfaceId, bool group, ActionActor actor, CancellationToken cancellationToken);

    Task OverrideAsync(UploadImageOverride command, Guid caseId, long expectedVersion,
        ActionActor actor, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> FilesAlreadyHeldAsync(
        IReadOnlyCollection<Guid> receiptIds, Guid? caseId, CancellationToken cancellationToken);
}
