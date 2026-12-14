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
        var assets = await FoldAssets(context, payload.CaseId, payload.OperationKey, payload.ImageCustodyRootRemoteId!)
            .AsNoTracking().ToDictionaryAsync(asset => asset.Id, cancellationToken);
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
        var waiting = decisions.Waiting.Count > 0;
        if (!waiting)
        {
            // Persist the exact move request before effects. A worker that
            // dies in Box leaves the identity for the next fold to prove.
            foreach (var claim in decisions.Rows.Values.Where(row => row.OwnsHash && row.VersionId == null))
            {
                var fileId = assets[claim.IntakeAssetId!.Value].BoxFileId;
                var fingerprint = CaseOperationReplay.Hash($"{payload.CaseId:N}:{fileId}");
                if (claim.RequestFingerprint is not null && claim.RequestFingerprint != fingerprint)
                {
                    throw new InvalidDataException("The image fold changed during custody.");
                }
                claim.RequestFingerprint = fingerprint;
            }
            await context.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (new(move, keep), waiting);
    }

    private static IQueryable<IntakeAssetEntity> FoldAssets(PegasusDbContext context,
        Guid caseId, string operation, string source)
    {
        var prefix = operation + ":photograph:";
        var recorded = from row in context.Set<CaseImageFilingEntity>()
                       join asset in context.IntakeAssets on row.IntakeAssetId equals asset.Id
                       where row.CaseId == caseId && row.OwnsHash && row.VersionId != null
                           && row.OperationKey.StartsWith(prefix) && asset.BoxParentFolderId != source
                       select asset;
        return context.IntakeAssets.Where(asset => asset.BoxParentFolderId == source).Concat(recorded);
    }

    // Save a partial proof as a batch, even when the next file failed.
    // Confirm only photographs proved in the Case folder. An unknown
    // location retains the request until another fold proves its parent.
    private async Task RecordPartialFoldAsync(Guid workId, string leaseToken, ImageMergePayload payload,
        ImageCaseFold files, CancellationToken cancellationToken)
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, payload.CaseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken) is not { } work)
        {
            return;
        }
        var destination = await context.Cases.SingleAsync(row => row.Id == payload.CaseId, cancellationToken);
        var intake = await context.ImageIntakes.SingleAsync(row => row.Id == payload.ImageIntakeId, cancellationToken);
        if (destination.CustodyRootRemoteId != payload.CaseCustodyRootRemoteId
            || intake.CustodyRootRemoteId != payload.ImageCustodyRootRemoteId
            || intake.MergedIntoCaseId != payload.CaseId || work.OperationKey != payload.OperationKey)
        {
            throw new InvalidDataException("The image fold changed during custody.");
        }
        await LockRecordCaptureAsync(context, intake.SubmissionGroupId, cancellationToken);
        var prefix = work.OperationKey + ":photograph:";
        var claims = await (
            from row in context.Set<CaseImageFilingEntity>()
            join asset in context.IntakeAssets on row.IntakeAssetId equals asset.Id
            where row.CaseId == payload.CaseId && row.OperationKey.StartsWith(prefix) && row.OwnsHash
                && row.VersionId == null && asset.BoxParentFolderId == payload.ImageCustodyRootRemoteId
            select new { Filing = row, Asset = asset }).ToArrayAsync(cancellationToken);
        var moved = new List<IntakeAssetEntity>();
        foreach (var claim in claims)
        {
            var id = claim.Asset.BoxFileId!;
            if (files.AtSource.Contains(id))
            {
                claim.Filing.RequestFingerprint = null;
            }
            else if (files.AtDestination.Contains(id) && files.Move.Contains(id))
            {
                moved.Add(claim.Asset);
            }
        }
        if (moved.Count != 0)
        {
            await RecordFoldedFilesAsync(context, intake, destination, work.OperationKey, moved, now, cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
