using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

internal sealed partial class EfQueuedCustodyProcessor
{
    private static string PhotographKey(WorkPayload payload, IntakeAssetRecord asset) =>
        $"{payload.OperationKey}:{PhotographOperation(asset.Kind)}:{asset.Id:N}";

    private async Task<(IntakeAssetEntity[] Assets, HashSet<string> Omitted, bool Waiting)> ReserveInstructionImagesAsync(
        WorkPayload payload, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = new List<CaseImageCandidate>();
        if (InstructionEvidenceImages.IsImage(payload.MediaType))
        {
            candidates.Add(new($"{payload.OperationKey}:source", DocumentSemanticRole.Image,
                payload.MediaType!, payload.SourceHash!, payload.SourceAssetId));
        }
        var assets = await context.IntakeAssets.AsNoTracking()
            .Where(asset => asset.IntakeReceiptId == payload.IntakeReceiptId && asset.Kind != "source")
            .ToArrayAsync(cancellationToken);
        candidates.AddRange(InstructionEvidenceImages.Ordered(assets.Select(EfIntakeReceiptStore.MapAsset))
            .Select(asset => new CaseImageCandidate(PhotographKey(payload, asset),
                DocumentSemanticRole.Image, asset.MediaType, asset.ContentHash, asset.Id)));
        if (candidates.Count == 0)
        {
            return (assets, new(StringComparer.OrdinalIgnoreCase), false);
        }
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var decisions = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            context, payload.CaseId, candidates, timeProvider.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var omitted = decisions.Rows.Values.Where(row => !row.OwnsHash).Select(row => row.OperationKey)
            .Concat(decisions.Waiting).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (assets, omitted, decisions.Waiting.Count > 0);
    }

    private async Task<(ImageCaseFold Files, bool Waiting)> ReserveFoldAsync(ImageMergePayload payload, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, payload.CaseId, cancellationToken);
        var intake = await context.ImageIntakes.AsNoTracking().SingleAsync(item =>
            item.Id == payload.ImageIntakeId && item.MergedIntoCaseId == payload.CaseId, cancellationToken);
        var assets = await context.IntakeAssets.AsNoTracking()
            .Where(asset => asset.BoxParentFolderId == payload.ImageCustodyRootRemoteId)
            .ToDictionaryAsync(asset => asset.Id, cancellationToken);
        var photos = await EfImageIntakeStore.ListPhotographsAsync(
            context, intake.OriginReceiptId, intake.SubmissionGroupId, cancellationToken);
        var decisions = await EfDocumentCustodyStore.ReserveCaseImagesAsync(
            context, payload.CaseId,
            photos.Where(photo => assets.ContainsKey(photo.Asset.Id)).Select(photo =>
                new CaseImageCandidate(IntakeImageOccurrenceIdentity.Folded(payload.OperationKey, photo.Asset.Id),
                    DocumentSemanticRole.Image, photo.Asset.MediaType, photo.Asset.ContentHash, photo.Asset.Id)),
            timeProvider.GetUtcNow(), cancellationToken);
        var move = new HashSet<string>(StringComparer.Ordinal);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in assets.Values)
        {
            var id = asset.BoxFileId ?? throw new InvalidDataException("The stored asset has no file identity.");
            var key = IntakeImageOccurrenceIdentity.Folded(payload.OperationKey, asset.Id);
            if (InstructionEvidenceImages.IsImage(asset.MediaType)
                && (!decisions.Rows.TryGetValue(key, out var filing) || !filing.OwnsHash))
            {
                keep.Add(id);
            }
            else
            {
                move.Add(id);
            }
        }
        if (move.Count + keep.Count != assets.Count || move.Overlaps(keep))
        {
            throw new InvalidDataException("The stored assets do not have distinct file identities.");
        }
        await transaction.CommitAsync(cancellationToken);
        return (new(move, keep), decisions.Waiting.Count > 0);
    }
}
