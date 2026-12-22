using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Support;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class CaseImagePendingException()
    : InvalidOperationException("image_filing_pending (retryable)");

internal sealed record CaseImageBatch(
    Dictionary<string, CaseImageFilingEntity> Rows, HashSet<string> Waiting)
{
    internal CaseImageFilingEntity this[string key] =>
        Rows.TryGetValue(key.Trim(), out var row) ? row : throw new CaseImagePendingException();

    internal CaseImageFilingEntity? ForImage(string key) =>
        Waiting.Contains(key.Trim()) ? throw new CaseImagePendingException() : Rows.GetValueOrDefault(key.Trim());
}

internal sealed partial class EfDocumentCustodyStore
{
    // Interactive filings and phone originals have no queue. Let the
    // versionless claimant finish without holding any lock, rechecking the
    // entire command (including authority) for at most three seconds of waiting.
    internal static async Task<T> AwaitImageClaimAsync<T>(Func<CancellationToken, Task<T>> attempt,
        CancellationToken cancellationToken, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        for (var retry = 1; retry <= 3; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await attempt(cancellationToken);
            }
            catch (CaseImagePendingException)
            {
                await delay(TimeSpan.FromMilliseconds(500 * retry), cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return await attempt(cancellationToken);
    }

    /// <summary>
    /// The lock order is Case or Triage, photo capture, document, then claims.
    /// Call after authority and document replay checks, before any remote
    /// write. The caller owns the transaction
    /// and retries it from the start on contention. The returned rows are
    /// tracked so the writer can bind the VersionId in the document save.
    /// A queue that commits first must resume under the same operation keys.
    /// </summary>
    internal static async Task<CaseImageBatch> ReserveCaseImagesAsync(
        PegasusDbContext context,
        Guid caseId,
        IEnumerable<CaseImageCandidate> candidates,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool existingOnly = false)
    {
        var images = CaseImageFiling.Prepare(candidates);
        if (images.Count == 0)
        {
            return new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
        }
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Case image custody requires the writer's transaction.");
        }

        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var rows = await context.Set<CaseImageFilingEntity>()
            .FromSqlRaw(ReserveCaseImagesSql,
                new SqlParameter("@caseId", SqlDbType.UniqueIdentifier) { Value = caseId },
                new SqlParameter("@images", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(images) },
                new SqlParameter("@existingOnly", SqlDbType.Bit) { Value = existingOnly },
                new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now })
            .AsTracking()
            .ToArrayAsync(cancellationToken);
        var decisions = rows.ToDictionary(row => row.OperationKey, StringComparer.OrdinalIgnoreCase);
        var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var image in images)
        {
            if (!decisions.TryGetValue(image.OperationKey, out var decision))
            {
                if (!existingOnly)
                {
                    waiting.Add(image.OperationKey);
                }
                continue;
            }
            if (!image.Matches(decision.Sha256, decision.IntakeAssetId, decision.StagedReceiptId)
                || decision.ReleasedAtUtc.HasValue)
            {
                throw new InvalidOperationException("The Case image filing no longer matches the requested operation.");
            }
            decision.IntakeAssetId ??= image.IntakeAssetId;
        }
        return new(decisions, waiting);
    }

    // An exhausted attempt can only abandon an unbound claim. Withdrawing
    // the association also ends the filing of that receipt's pending copies.
    // Reconciliation checks the same active link before any remote write.
    internal static async Task ReleaseReceiptAsync(
        PegasusDbContext context, Guid caseId, Guid receiptId, DateTimeOffset now,
        CancellationToken cancellationToken, bool withdrawing = false)
    {
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var abandoned = await context.Set<CaseImageFilingEntity>().Where(row =>
            row.CaseId == caseId && row.OwnsHash
            && (row.OperationKey.StartsWith("case-intake:") || row.OperationKey.StartsWith("upload:"))
            && (context.IntakeAssets.Any(asset => asset.Id == row.IntakeAssetId && asset.IntakeReceiptId == receiptId)
                || context.IntakeStagedReceipts.Any(stage => stage.Id == row.StagedReceiptId
                    && stage.WorkItem != null && stage.WorkItem.ProcessedReceiptId == receiptId))
            && (row.VersionId == null || withdrawing && context.Set<DocumentVersionEntity>()
                .Any(version => version.Id == row.VersionId && version.CustodyStatus == DocumentCustodyStatus.Pending)))
            .ToArrayAsync(cancellationToken);
        var hashes = abandoned.Select(row => row.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (withdrawing)
        {
            // The pending owner may predate this table.
            var prefix = $"case-intake:{caseId:N}:{receiptId:N}:";
            hashes.UnionWith(await (
                from occurrence in context.Set<DocumentOccurrenceEntity>()
                join version in context.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                where occurrence.CaseId == caseId && occurrence.OperationKey.StartsWith(prefix)
                    && version.CustodyStatus == DocumentCustodyStatus.Pending
                select version.Sha256).ToArrayAsync(cancellationToken));
        }
        await ReleaseAsync(context, caseId, abandoned, hashes, now, cancellationToken, receiptId);
    }

    internal static async Task ReleaseFailedWorkAsync(PegasusDbContext context, ExternalWorkItemEntity work,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (work.State != ExternalWorkStatePersistence.Failed || work.CaseId is not { } caseId
            || work.Kind is not (ExternalWorkKinds.CreateCaseCustody or ExternalWorkKinds.MergeImageCaseCustody
                or ExternalWorkKinds.CopyTriageCaseFiles))
        {
            return;
        }
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        await ReleaseUnboundWorkImagesAsync(context, work, caseId, now, cancellationToken);
    }

    // A source hold can outlive the copy lease. Also check deferred and
    // interrupted copies when preparing dispatch, since the hold excludes
    // them from dispatch and they cannot release their own claims.
    internal static async Task ReleaseHeldTriageImagesAsync(
        PegasusDbContext context, IDbContextFactory<PegasusDbContext> contextFactory, Guid? workId,
        DateTimeOffset now, ILogger logger, CancellationToken cancellationToken)
    {
        var copies = await Parked(context).Where(work => context.Set<CaseImageFilingEntity>().Any(row =>
                row.CaseId == work.CaseId && row.OwnsHash && row.VersionId == null
                && row.OperationKey.StartsWith(Custody.EfTriageCaseFilesCopy.FileKeyStart
                    + work.SourceCaseId!.Value.ToString().Replace("-", string.Empty) + ":")))
            .ToArrayAsync(cancellationToken);
        foreach (var copy in copies)
        {
            var target = copy.CaseId!.Value;
            try
            {
                await StoreConcurrencyRetry.ExecuteAsync(async token =>
                {
                    await using var db = await contextFactory.CreateDbContextAsync(token);
                    await using var transaction = await db.Database.BeginReadCommittedAsync(token);
                    await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(db, target, token);
                    if (await Parked(db).AnyAsync(work => work.Id == copy.Id && work.CaseId == target
                        && work.SourceCaseId == copy.SourceCaseId, token))
                    {
                        await ReleaseUnboundWorkImagesAsync(db, copy, target, now, token);
                        await db.SaveChangesAsync(token);
                    }
                    await transaction.CommitAsync(token);
                }, cancellationToken);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                // A later sweep can retry this copy without delaying other Cases.
                LogCopyReleaseFailure(logger, copy.Id, target, ExceptionLogText.TypeOrSql(exception));
            }
        }

        IQueryable<ExternalWorkItemEntity> Parked(PegasusDbContext db)
        {
            var holds = EfCaseFolderHold.Active(db);
            return db.ExternalWorkItems.AsNoTracking().Where(work =>
                work.Kind == ExternalWorkKinds.CopyTriageCaseFiles && work.CaseId != null && work.SourceCaseId != null
                && (workId == null || work.Id == workId)
                && work.State != ExternalWorkStatePersistence.Completed && work.State != ExternalWorkStatePersistence.Failed
                && (work.State != ExternalWorkStatePersistence.Processing || work.LeaseExpiresAtUtc <= now)
                && holds.Any(hold => hold.WorkId == work.SourceCaseId));
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Could not release image claims for Triage copy {WorkId} into Case {CaseId} ({ErrorType}).")]
    private static partial void LogCopyReleaseFailure(ILogger logger, Guid workId, Guid caseId, string errorType);

    private static async Task ReleaseUnboundWorkImagesAsync(PegasusDbContext context, ExternalWorkItemEntity work,
        Guid caseId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var prefix = work.Kind == ExternalWorkKinds.CopyTriageCaseFiles && work.SourceCaseId is { } sourceId
            ? Custody.EfTriageCaseFilesCopy.FileKeyPrefix(sourceId)
            : work.OperationKey + ":";
        var abandoned = await context.Set<CaseImageFilingEntity>()
            .Where(row => row.CaseId == caseId && row.OwnsHash && row.VersionId == null
                && row.OperationKey.StartsWith(prefix)
                && (work.Kind != ExternalWorkKinds.MergeImageCaseCustody || row.RequestFingerprint == null))
            .ToArrayAsync(cancellationToken);
        await ReleaseAsync(context, caseId, abandoned,
            abandoned.Select(row => row.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase), now, cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1305:Specify IFormatProvider",
        Justification = "SQL Server converts the association version in the replay key predicate.")]
    internal static async Task ReleaseAsync(PegasusDbContext context, Guid caseId,
        CaseImageFilingEntity[] abandoned, HashSet<string> hashes, DateTimeOffset now, CancellationToken cancellationToken,
        Guid? departingReceipt = null)
    {
        if (hashes.Count == 0)
        {
            return;
        }
        // Another arrival might already own a withdrawn legacy version's
        // bytes (the mail was linked back and withdrawn again).
        var leaving = abandoned.Select(row => row.Id).ToArray();
        var skips = await context.Set<CaseImageFilingEntity>().Where(row =>
            row.CaseId == caseId && !row.OwnsHash && row.ReleasedAtUtc == null && row.OverriddenAtUtc == null
            && !row.OperationKey.StartsWith("discard:")
            && hashes.Contains(row.Sha256)
            // A return can reuse a live pending occurrence only. Never
            // revive a removed or failed version when another link leaves.
            && !(from occurrence in context.Set<DocumentOccurrenceEntity>()
                 join version in context.Set<DocumentVersionEntity>() on occurrence.VersionId equals version.Id
                 where occurrence.CaseId == caseId && occurrence.OperationKey == row.OperationKey
                     && (version.IsLogicallyRemoved || version.CustodyStatus == DocumentCustodyStatus.Failed)
                 select occurrence.Id).Any()
            && !context.Set<CaseImageFilingEntity>().Any(owner => owner.CaseId == caseId
                && owner.Sha256 == row.Sha256 && owner.OwnsHash && !leaving.Contains(owner.Id))
            && !context.Set<CaseDocumentEntity>().Any(document =>
                document.CaseId == caseId && context.Set<DocumentVersionEntity>().Any(version =>
                    version.DocumentId == document.Id && version.Sha256 == row.Sha256
                    && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                    && (version.IsCurrent || version.IsLogicallyRemoved
                        || context.Set<DocumentOccurrenceEntity>().Any(photo => photo.CaseId == caseId
                            && photo.DocumentId == document.Id && photo.SemanticRole == DocumentSemanticRole.Image)))))
            .ToArrayAsync(cancellationToken);
        var replacements = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (skips.Length > 0)
        {
            // A plan can already be complete when its only photograph was
            // passed over. Hand its retained original to pending custody in
            // this transaction. The original plan and History stay immutable.
            var ids = skips.Where(row => row.IntakeAssetId.HasValue &&
                    (row.OperationKey.StartsWith("case-intake:", StringComparison.Ordinal)
                        || row.OperationKey.StartsWith("upload:", StringComparison.Ordinal)))
                .Select(row => row.IntakeAssetId!.Value).ToArray();
            var assets = await (
                from asset in context.IntakeAssets
                join link in context.IntakeManualAssociations on asset.IntakeReceiptId equals link.IntakeReceiptId
                where ids.Contains(asset.Id) && link.IsActive && link.CaseId == caseId
                    && asset.IntakeReceiptId != departingReceipt
                    && !context.IntakeMutationHistory.Any(history =>
                        history.IntakeReceiptId == asset.IntakeReceiptId && history.CaseId == caseId
                        && history.EventType == EfCaseFilingReplayStore.ReplayExhaustedEventType
                        && history.OperationKey.EndsWith(":" + link.Version.ToString()))
                select new
                {
                    Asset = asset,
                    Planned = context.IntakeMutationHistory.Any(history =>
                        history.IntakeReceiptId == asset.IntakeReceiptId && history.CaseId == caseId
                        && history.EventType == EfCaseFilingReplayStore.PromotionStartedEventType)
                }).ToDictionaryAsync(item => item.Asset.Id, cancellationToken);
            var successors = skips.Where(row => row.IntakeAssetId is { } id && assets.ContainsKey(id))
                .OrderBy(row => row.RecordedAtUtc).ThenBy(row => row.Id)
                .DistinctBy(row => row.Sha256, StringComparer.OrdinalIgnoreCase).ToArray();
            if (successors.Length != 0)
            {
                // SQL Server enforces the filtered unique index per statement.
                // Remove the old owner before assigning its successor.
                foreach (var row in abandoned)
                {
                    Release(row);
                }
                await context.SaveChangesAsync(cancellationToken);
                var pending = new List<(CaseImageFilingEntity Filing, IntakeAssetEntity Asset)>();
                foreach (var successor in successors)
                {
                    replacements.Add(successor.Sha256);
                    successor.OwnsHash = true;
                    var arrival = assets[successor.IntakeAssetId!.Value];
                    if (arrival.Planned)
                    {
                        pending.Add((successor, arrival.Asset));
                    }
                    // A link without a plan is still in its original queue.
                }
                await EfCaseArtifactCustody.QueueReopenedImagesAsync(context, caseId, pending, now, cancellationToken);
            }
        }
        foreach (var filing in abandoned.Concat(skips.Where(row => !replacements.Contains(row.Sha256))))
        {
            Release(filing);
        }

        void Release(CaseImageFilingEntity filing)
        {
            // A withdrawn pending occurrence keeps its version. Free its
            // unique binding so a later link can resume that same version.
            filing.VersionId = null;
            filing.OwnsHash = false;
            filing.ReleasedAtUtc = now;
            filing.OperationKey = $"released:{filing.Id:N}";
        }
    }

    // One event for the arrival, however many pictures were omitted or
    // how often custody resumes it. Its presentation belongs to OperatorLabels.
    internal static async Task RecordDuplicateAsync(
        PegasusDbContext context, Guid caseId, string arrival, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var hash = CaseOperationReplay.Hash($"{caseId:N}:{arrival}");
        var key = $"duplicate-image:{hash}";
        var actor = ActionActor.SystemWorker("intake-processing");
        var authority = await CaseMutationGuard.LoadAsync(context, caseId, cancellationToken)
            ?? throw new InvalidOperationException("The image destination is unavailable.");
        if (authority.Workflow is { } workflow)
        {
            if (await context.CaseWorkflowEvents.AnyAsync(
                row => row.CaseId == caseId && row.OperationKey == key, cancellationToken))
            {
                return;
            }
            var before = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            CaseMutationHistory.Add(context, workflow, actor, key, CaseImageFiling.DuplicateEvent,
                CaseImageFiling.DuplicateEvent, hash, before, workflow.Version, "{}", "{}", "case-image-v1", now);
        }
        else if (!await context.TriageHistory.AnyAsync(
            row => row.TriageCaseId == caseId && row.OperationKey == key, cancellationToken))
        {
            EfTriageStore.AppendHistoryAt(context, authority.Triage!, CaseImageFiling.DuplicateEvent,
                actor, key, CaseImageFiling.DuplicateEvent, hash, now);
        }
    }

    internal sealed record HeldImage(Guid CaseId, string Sha256);

    // Both conversation pages ask about exact Case/hash pairs. A promise
    // to move a file has no version and cannot appear as a filed picture.
    internal static Task<HeldImage[]> HeldImagesAsync(PegasusDbContext db, HeldImage[] wanted,
        CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<HeldImage>(HeldImagesSql,
            new SqlParameter("@pictures", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(wanted) })
            .ToArrayAsync(cancellationToken);

    // Read from the Case's own documents and their versions. The occurrence
    // operation names the receipt of automatic evidence, including versions
    // made before reservations. Its 32-character receipt id starts at 46.
    // A kept pending copy still counts unless its receipt left this Case.
    private const string StoredImagePredicateSql = """
          AND (v.IsCurrent = 1 OR v.IsLogicallyRemoved = 1 OR EXISTS (
              SELECT 1 FROM dbo.DocumentOccurrences AS photo
              WHERE photo.CaseId = d.CaseId AND photo.DocumentId = d.Id AND photo.SemanticRole = N'Image'))
          AND (v.CustodyStatus = N'Confirmed' OR
              (v.CustodyStatus = N'Pending' AND v.PendingContentStorageKey IS NOT NULL AND NOT EXISTS (
                  SELECT 1 FROM dbo.DocumentOccurrences AS o
                  WHERE o.CaseId = d.CaseId AND o.VersionId = v.Id AND o.OperationKey LIKE N'case-intake:%'
                    AND NOT EXISTS (
                        SELECT 1 FROM dbo.IntakeManualAssociations AS a
                        WHERE a.CaseId = d.CaseId AND a.IsActive = 1 AND a.IntakeReceiptId =
                            TRY_CONVERT(uniqueidentifier, STUFF(STUFF(STUFF(STUFF(
                                SUBSTRING(o.OperationKey, 46, 32), 21, 0, '-'), 17, 0, '-'), 13, 0, '-'), 9, 0, '-'))))))
        """;

    // Read each Case's documents once, then match exact pairs. Joining
    // every requested hash to its Case first multiplies the version reads.
    private const string HeldImagesSql = $"""
        DECLARE @wanted TABLE (CaseId uniqueidentifier, Sha256 nchar(64), PRIMARY KEY (CaseId, Sha256));
        INSERT @wanted SELECT CaseId, Sha256 FROM OPENJSON(@pictures)
        WITH (CaseId uniqueidentifier, Sha256 nchar(64));

        SELECT d.CaseId, v.Sha256
        FROM (SELECT DISTINCT CaseId FROM @wanted) AS c
        JOIN dbo.CaseDocuments AS d ON d.CaseId = c.CaseId
        JOIN dbo.DocumentVersions AS v ON v.DocumentId = d.Id
        WHERE EXISTS (SELECT 1 FROM @wanted AS w WHERE w.CaseId = d.CaseId AND w.Sha256 = v.Sha256)
        {StoredImagePredicateSql}
        UNION
        SELECT w.CaseId, w.Sha256
        FROM @wanted AS w
        JOIN dbo.[CaseImageFilings] AS f ON f.CaseId = w.CaseId AND f.Sha256 = w.Sha256
        JOIN dbo.DocumentVersions AS v ON v.Id = f.VersionId
        WHERE f.OwnsHash = 1 AND (v.CustodyStatus = N'Confirmed'
            OR (v.CustodyStatus = N'Pending' AND v.PendingContentStorageKey IS NOT NULL));
        """;

    private const string ReserveCaseImagesSql = $"""
        DECLARE @incoming TABLE (
            OperationKey nvarchar(256) PRIMARY KEY, Sha256 nchar(64) NOT NULL,
            IntakeAssetId uniqueidentifier NULL, StagedReceiptId uniqueidentifier NULL, Ordinal int NOT NULL);
        INSERT @incoming
        SELECT OperationKey, Sha256, IntakeAssetId, StagedReceiptId, Ordinal
        FROM OPENJSON(@images) WITH (
            OperationKey nvarchar(256), Sha256 nchar(64), IntakeAssetId uniqueidentifier,
            StagedReceiptId uniqueidentifier, Ordinal int);

        DECLARE @stored TABLE (Sha256 nchar(64) PRIMARY KEY);
        INSERT @stored
        SELECT DISTINCT v.Sha256
        FROM dbo.CaseDocuments AS d
        JOIN dbo.DocumentVersions AS v ON v.DocumentId = d.Id
        WHERE d.CaseId = @caseId AND v.Sha256 IN (SELECT Sha256 FROM @incoming)
        {StoredImagePredicateSql};

        -- Failed custody is no proof of a copy. Free the unique key before
        -- choosing a successor, including for operations from an older build.
        UPDATE filing SET OwnsHash = 0, ReleasedAtUtc = @now,
            OperationKey = CONCAT(N'released:', REPLACE(CONVERT(nvarchar(36), filing.Id), '-', ''))
        FROM dbo.CaseImageFilings AS filing
        JOIN dbo.DocumentVersions AS version ON version.Id = filing.VersionId
        WHERE filing.CaseId = @caseId AND filing.OwnsHash = 1 AND version.CustodyStatus = N'Failed'
          AND filing.Sha256 IN (SELECT Sha256 FROM @incoming);

        WITH fresh AS (
            SELECT i.*, ROW_NUMBER() OVER (PARTITION BY i.Sha256 ORDER BY i.Ordinal) AS sequenceNumber
            FROM @incoming AS i
            WHERE NOT EXISTS (
                SELECT 1 FROM dbo.CaseImageFilings AS prior
                WHERE prior.CaseId = @caseId AND prior.OperationKey = i.OperationKey))
        INSERT dbo.CaseImageFilings
            (Id, CaseId, OperationKey, Sha256, IntakeAssetId, StagedReceiptId, OwnsHash, RecordedAtUtc)
        SELECT NEWID(), @caseId, i.OperationKey, i.Sha256, i.IntakeAssetId, i.StagedReceiptId,
               CASE WHEN held.Sha256 IS NULL AND owner.Id IS NULL AND i.sequenceNumber = 1 THEN 1 ELSE 0 END, @now
        FROM fresh AS i
        LEFT JOIN @stored AS held ON held.Sha256 = i.Sha256
        LEFT JOIN dbo.CaseImageFilings AS owner
            ON owner.CaseId = @caseId AND owner.Sha256 = i.Sha256 AND owner.OwnsHash = 1
        WHERE held.Sha256 IS NOT NULL OR (@existingOnly = 0 AND (
            owner.Id IS NULL OR owner.VersionId IS NOT NULL OR EXISTS (
                SELECT 1 FROM @incoming AS sibling WHERE sibling.OperationKey = owner.OperationKey)));

        SELECT filing.*
        FROM @incoming AS i
        JOIN dbo.CaseImageFilings AS filing
            ON filing.CaseId = @caseId AND filing.OperationKey = i.OperationKey;
        """;
}
