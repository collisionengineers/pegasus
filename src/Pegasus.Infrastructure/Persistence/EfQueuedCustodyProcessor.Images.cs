using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Custody;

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

    /// <summary>Files a split took from the folder of <paramref name="Source"/>, and what stays there.</summary>
    private sealed record SplitMove(
        CaseCustodyRoot Source,
        IReadOnlyList<(Guid AssetId, string FileId, string VersionId, string ContentHash)> Files,
        IReadOnlySet<string> Keep);

    /// <summary>The record's files that another Vehicle images record's folder still holds.</summary>
    private static async Task<IReadOnlyList<SplitMove>> LoadSplitMovesAsync(
        PegasusDbContext context, Guid imageIntakeId, Guid[] assetIds, CancellationToken cancellationToken)
    {
        var held = await (
            from asset in context.IntakeAssets.AsNoTracking()
            join source in context.ImageIntakes.AsNoTracking()
                on asset.BoxParentFolderId equals source.CustodyRootRemoteId
            where assetIds.Contains(asset.Id) && source.Id != imageIntakeId
                && asset.BoxFileId != null && asset.BoxVersionId != null
            select new
            {
                asset.Id, FileId = asset.BoxFileId!, VersionId = asset.BoxVersionId!, asset.ContentHash,
                SourceId = source.Id, Root = source.CustodyRootRemoteId!, Reference = source.ImageIntakeReference
            }).ToArrayAsync(cancellationToken);
        var moves = new List<SplitMove>();
        foreach (var source in held.GroupBy(row => new { row.SourceId, row.Root, row.Reference }))
        {
            var files = source.Select(row => (row.Id, row.FileId, row.VersionId, row.ContentHash)).ToArray();
            var keep = await context.IntakeAssets.AsNoTracking()
                .Where(asset => asset.BoxParentFolderId == source.Key.Root && asset.BoxFileId != null
                    && !assetIds.Contains(asset.Id))
                .Select(asset => asset.BoxFileId!)
                .ToArrayAsync(cancellationToken);
            moves.Add(new(
                new(source.Key.SourceId, source.Key.Root, source.Key.Reference),
                files,
                keep.ToHashSet(StringComparer.Ordinal)));
        }
        return moves;
    }

    /// <summary>
    /// Moves the files a split took into the record's own folder, by the same
    /// move that folds a record into its Case. A file keeps its identity and
    /// version. An attempt that stopped part way finds the files it moved in
    /// the new folder, so the work's next attempt finishes it.
    /// </summary>
    private async Task<(Guid AssetId, CustodyDocumentVersion Version)[]> MoveSplitAssetsAsync(
        ImageCreatePayload payload,
        CaseCustodyRoot root,
        CustodyEffectLeaseGuard leaseGuard,
        CancellationToken cancellationToken)
    {
        foreach (var move in payload.SplitMoves)
        {
            await caseCustody.MergeImageCaseContentsAsync(
                move.Source,
                root,
                $"{payload.OperationKey}:split:{move.Source.CaseId:N}",
                new ImageCaseFold(
                    move.Files.Select(file => file.FileId).ToHashSet(StringComparer.Ordinal), move.Keep),
                leaseGuard,
                cancellationToken);
        }
        return [.. payload.SplitMoves.SelectMany(move => move.Files).Select(file => (
            file.AssetId,
            new CustodyDocumentVersion(root.CaseId, file.FileId, file.ContentHash, file.VersionId, file.VersionId)))];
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
    private static readonly TimeSpan ImageMoveBatchBudget = TimeSpan.FromSeconds(20);
    private static readonly FailedImageMoveCursor DefaultFailedImageMoveCursor = new();

    /// <summary>
    /// Process-local cursor for rotating failed image-merge move checks across
    /// sweep runs so always-timing-out merges cannot starve later work items.
    /// </summary>
    internal sealed class FailedImageMoveCursor
    {
        private readonly object gate = new();
        private Guid? lastCheckedId;

        internal Guid? Get()
        {
            lock (gate)
            {
                return lastCheckedId;
            }
        }

        internal void Set(Guid? value)
        {
            lock (gate)
            {
                lastCheckedId = value;
            }
        }
    }

    private sealed record FailedImageMoveCandidate(Guid Id, Guid? ImageIntakeId, string OperationKey, Guid? CaseId);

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
        CancellationToken cancellationToken, FailedImageMoveCursor? cursor = null,
        TimeSpan? batchBudget = null, TimeSpan? checkLimit = null, EfCaseFolderHold? caseFolderHold = null)
    {
        if (maximumItems <= 0)
        {
            return;
        }
        var activeCursor = cursor ?? DefaultFailedImageMoveCursor;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var holds = EfCaseFolderHold.Active(db);
        var candidates = db.ExternalWorkItems.Where(work =>
            work.Kind == ExternalWorkKinds.MergeImageCaseCustody && work.State == ExternalWorkStatePersistence.Failed
            && work.ImageIntakeId != null && work.CaseId != null
            && !holds.Any(hold => hold.WorkId == work.CaseId)
            && db.Set<CaseImageFilingEntity>().Any(row => row.CaseId == work.CaseId && row.OwnsHash
                && row.VersionId == null && row.RequestFingerprint != null
                && row.OperationKey.StartsWith(work.OperationKey + ":photograph:")));
        // Start strictly after the last checked work id and wrap around so two
        // always-timing-out merges cannot consume the whole batch budget every run.
        var after = activeCursor.Get();
        FailedImageMoveCandidate[] afterItems = after is { } lastId
            ? await candidates
                .Where(work => work.Id.CompareTo(lastId) > 0)
                .OrderBy(work => work.Id).Take(maximumItems)
                .Select(work => new FailedImageMoveCandidate(work.Id, work.ImageIntakeId, work.OperationKey, work.CaseId))
                .ToArrayAsync(cancellationToken)
            : [];
        var remaining = maximumItems - afterItems.Length;
        FailedImageMoveCandidate[] wrapItems = remaining > 0
            ? await (after is { } wrapId
                    ? candidates.Where(work => work.Id.CompareTo(wrapId) <= 0)
                    : candidates)
                .OrderBy(work => work.Id).Take(remaining)
                .Select(work => new FailedImageMoveCandidate(work.Id, work.ImageIntakeId, work.OperationKey, work.CaseId))
                .ToArrayAsync(cancellationToken)
            : [];
        var failed = afterItems.Length == 0 ? wrapItems
            : wrapItems.Length == 0 ? afterItems
            : [.. afterItems, .. wrapItems];
        if (failed.Length == 0)
        {
            activeCursor.Set(null);
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(batchBudget ?? ImageMoveBatchBudget);
        var perMergeLimit = checkLimit ?? ImageMoveCheckLimit;
        foreach (var work in failed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                break;
            }
            activeCursor.Set(work.Id);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            limit.CancelAfter(perMergeLimit);
            try
            {
                await ResolveFailedImageMoveAsync(factory, custody, work.Id, work.ImageIntakeId!.Value,
                    work.CaseId!.Value, work.OperationKey, now, caseFolderHold, limit.Token, cancellationToken);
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
        EfCaseFolderHold? caseFolderHold, CancellationToken checkCancellationToken, CancellationToken saveCancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(checkCancellationToken);
        var payload = await LoadImageMergePayloadAsync(db, imageIntakeId, operationKey, checkCancellationToken);
        if (payload.CaseId != caseId || payload.ImageCustodyRootRemoteId is not { } source
            || payload.CaseCustodyRootRemoteId is not { } destination)
        {
            throw new InvalidDataException("The image fold changed during custody.");
        }
        var prefix = operationKey + ":photograph:";
        var holds = EfCaseFolderHold.Active(db);
        var ids = await (
            from row in db.Set<CaseImageFilingEntity>()
            join asset in db.IntakeAssets on row.IntakeAssetId equals asset.Id
            where row.CaseId == caseId && row.OwnsHash && row.VersionId == null
                && row.RequestFingerprint != null && row.OperationKey.StartsWith(prefix)
                && asset.BoxParentFolderId == source && asset.BoxFileId != null
                // An earlier merge on this page may have just placed the hold.
                && !holds.Any(hold => hold.WorkId == caseId)
            select asset.BoxFileId!).ToArrayAsync(checkCancellationToken);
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
                new(caseId, destination, payload.CaseRootReference), files, checkCancellationToken);
            if (files.Unproved.Count != 0)
            {
                throw new IOException("The image fold locations could not be checked.");
            }
        }
        catch (CaseFolderMissingException missing) when (caseFolderHold is not null && missing.FolderId == destination)
        {
            if (!await caseFolderHold.HoldAsync(caseId, missing.FolderId, checkCancellationToken))
            {
                throw;
            }
        }
        finally
        {
            // A full read can also prove that every requested file is gone.
            // If a later read failed or timed out, keep any earlier positive
            // proof under the caller's token so an expired check limit does
            // not drop it.
            if (files.Unproved.Count < files.Move.Count)
            {
                await StoreConcurrencyRetry.ExecuteAsync(token =>
                    RecordPartialFoldAsync(factory, workId, null, payload, files, () => now, token),
                    saveCancellationToken);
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
