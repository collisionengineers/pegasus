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
        var files = new ImageCaseFold(move, keep);
        if (!waiting)
        {
            // Persist the exact move request before effects. A worker that
            // dies in Box leaves the identity for the next fold to prove.
            foreach (var claim in decisions.Rows.Values.Where(row => row.OwnsHash && row.VersionId == null))
            {
                var fileId = assets[claim.IntakeAssetId!.Value].BoxFileId!;
                var fingerprint = CaseOperationReplay.Hash($"{payload.CaseId:N}:{fileId}");
                if (claim.RequestFingerprint is not null && claim.RequestFingerprint != fingerprint)
                {
                    throw new InvalidDataException("The image fold changed during custody.");
                }
                if (claim.RequestFingerprint is not null)
                {
                    // A previous attempt may have stopped inside Box.
                    // Never infer that it did nothing from this attempt.
                    files.Moving(fileId);
                }
                claim.RequestFingerprint = fingerprint;
            }
            await context.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (files, waiting);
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

    private static readonly TimeSpan ImageMoveCheckLimit = TimeSpan.FromSeconds(10);

    private static async Task LocateUnprovedAsync(ICaseCustody custody, CaseCustodyRoot imageRoot,
        CaseCustodyRoot caseRoot, ImageCaseFold files)
    {
        if (files.Unproved.Count != 0)
        {
            using var limit = new CancellationTokenSource(ImageMoveCheckLimit);
            try
            {
                await custody.LocateImageCaseFilesAsync(imageRoot, caseRoot, files, limit.Token);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception)
                || exception is OperationCanceledException)
            {
                // Preserve the original move failure. The sweep retries the
                // missing proof, never the move, and logs its own failures.
            }
        }
    }

    // A worker can lose a move's reply and its lease. Once the work is
    // terminal, revisit only the outstanding file identities. Do all remote
    // reads outside the transaction and recheck the work and both roots inside.
    internal static async Task ResolveFailedImageMovesAsync(IDbContextFactory<PegasusDbContext> factory,
        ICaseCustody custody, DateTimeOffset now, int maximumItems, Action<Guid, Exception> onFailure,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var failed = await db.ExternalWorkItems.Where(work =>
                work.Kind == ExternalWorkKinds.MergeImageCaseCustody && work.State == ExternalWorkStatePersistence.Failed
                && work.ImageIntakeId != null && work.CaseId != null
                && db.Set<CaseImageFilingEntity>().Any(row => row.CaseId == work.CaseId && row.OwnsHash
                    && row.VersionId == null && row.RequestFingerprint != null
                    && row.OperationKey.StartsWith(work.OperationKey + ":photograph:")))
            .OrderBy(work => work.Id).Take(maximumItems)
            .Select(work => new { work.Id, work.ImageIntakeId, work.OperationKey, work.CaseId })
            .ToArrayAsync(cancellationToken);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        foreach (var work in failed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                break;
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            limit.CancelAfter(ImageMoveCheckLimit);
            try
            {
                await ResolveFailedImageMoveAsync(factory, custody, work.Id, work.ImageIntakeId!.Value,
                    work.CaseId!.Value, work.OperationKey, now, limit.Token);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && (IntakeExceptionPolicy.IsRecoverable(exception) || exception is OperationCanceledException))
            {
                onFailure(work.Id, exception);
            }
        }
    }

    private static async Task ResolveFailedImageMoveAsync(IDbContextFactory<PegasusDbContext> factory,
        ICaseCustody custody, Guid workId, Guid imageIntakeId, Guid caseId, string operationKey, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var payload = await LoadImageMergePayloadAsync(db, imageIntakeId, operationKey, cancellationToken);
        if (payload.CaseId != caseId || payload.ImageCustodyRootRemoteId is not { } source
            || payload.CaseCustodyRootRemoteId is not { } destination)
        {
            throw new InvalidDataException("The image fold changed during custody.");
        }
        var prefix = operationKey + ":photograph:";
        var ids = await (
            from row in db.Set<CaseImageFilingEntity>()
            join asset in db.IntakeAssets on row.IntakeAssetId equals asset.Id
            where row.CaseId == caseId && row.OwnsHash && row.VersionId == null
                && row.RequestFingerprint != null && row.OperationKey.StartsWith(prefix)
                && asset.BoxParentFolderId == source && asset.BoxFileId != null
            select asset.BoxFileId!).ToArrayAsync(cancellationToken);
        if (ids.Length == 0)
        {
            return;
        }
        var files = new ImageCaseFold(ids.ToHashSet(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
        foreach (var id in ids)
        {
            files.Moving(id);
        }
        try
        {
            await custody.LocateImageCaseFilesAsync(new(imageIntakeId, source, payload.ImageReference),
                new(caseId, destination, payload.CaseRootReference), files, cancellationToken);
            if (files.Unproved.Count != 0)
            {
                throw new IOException("The image fold locations could not be checked.");
            }
        }
        finally
        {
            // A full read can also prove that every requested file is gone.
            // If a later read failed, keep any earlier positive proof.
            if (files.Unproved.Count < files.Move.Count)
            {
                await StoreConcurrencyRetry.ExecuteAsync(token =>
                    RecordPartialFoldAsync(factory, workId, null, payload, files, () => now, token), cancellationToken);
            }
        }
    }

    // Save a partial proof as a batch, even when the next file failed.
    // Confirm only photographs proved in the Case folder. An unknown
    // location retains the request until a retry or the sweep accounts for the file.
    private static async Task RecordPartialFoldAsync(IDbContextFactory<PegasusDbContext> factory,
        Guid workId, string? leaseToken, ImageMergePayload payload, ImageCaseFold files, Func<DateTimeOffset> utcNow,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, payload.CaseId, cancellationToken);
        var now = utcNow();
        var work = leaseToken is not null
            ? await TakeCompletableWorkAsync(context, workId, leaseToken, now, cancellationToken)
            : await context.ExternalWorkItems.SingleOrDefaultAsync(item => item.Id == workId
                && item.State == ExternalWorkStatePersistence.Failed && item.CaseId == payload.CaseId
                && item.ImageIntakeId == payload.ImageIntakeId, cancellationToken);
        if (work is null)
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
        var unused = new List<CaseImageFilingEntity>();
        foreach (var claim in claims)
        {
            var id = claim.Asset.BoxFileId!;
            if (!files.Move.Contains(id) || claim.Filing.RequestFingerprint != CaseOperationReplay.Hash($"{payload.CaseId:N}:{id}"))
            {
                continue;
            }
            if (files.AtDestination.Contains(id))
            {
                moved.Add(claim.Asset);
            }
            else if (!files.Unproved.Contains(id))
            {
                // Never attempted, at source, or gone from both folders. On a live
                // attempt failure settlement decides whether to release.
                claim.Filing.RequestFingerprint = null;
                if (leaseToken is null)
                {
                    unused.Add(claim.Filing);
                }
            }
        }
        if (moved.Count != 0)
        {
            await RecordFoldedFilesAsync(context, intake, destination, work.OperationKey, moved, now, cancellationToken);
        }
        if (unused.Count != 0)
        {
            await EfDocumentCustodyStore.ReleaseAsync(context, payload.CaseId, [.. unused],
                unused.Select(row => row.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase), now, cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
