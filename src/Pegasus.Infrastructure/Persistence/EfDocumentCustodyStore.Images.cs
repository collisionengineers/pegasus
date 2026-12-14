using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class CaseImagePendingException()
    : InvalidOperationException("Another filing of the Case image is awaiting custody.");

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
    // entire command (including authority) until the caller cancels.
    internal static async Task<T> AwaitImageClaimAsync<T>(Func<CancellationToken, Task<T>> attempt,
        CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromMilliseconds(500);
        while (true)
        {
            try
            {
                return await attempt(cancellationToken);
            }
            catch (CaseImagePendingException)
            {
                await Task.Delay(delay, cancellationToken);
                delay = delay * 2 < ImageCustodyRetryPolicy.FolderWait ? delay * 2 : ImageCustodyRetryPolicy.FolderWait;
            }
        }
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
        await ReleaseAsync(context, caseId, abandoned, hashes, now, cancellationToken);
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
        var prefix = work.Kind == ExternalWorkKinds.CopyTriageCaseFiles && work.SourceCaseId is { } sourceId
            ? Custody.EfTriageCaseFilesCopy.FileKeyPrefix(sourceId)
            : work.OperationKey + ":";
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var abandoned = await context.Set<CaseImageFilingEntity>()
            .Where(row => row.CaseId == caseId && row.OwnsHash && row.VersionId == null
                && row.OperationKey.StartsWith(prefix)).ToArrayAsync(cancellationToken);
        await ReleaseAsync(context, caseId, abandoned,
            abandoned.Select(row => row.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase), now, cancellationToken);
    }

    internal static async Task ReleaseAsync(PegasusDbContext context, Guid caseId,
        CaseImageFilingEntity[] abandoned, HashSet<string> hashes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (hashes.Count == 0)
        {
            return;
        }
        // Reopen dependent decisions too. Keep intentional copies and skips
        // proved independently by a confirmed document.
        var skips = await context.Set<CaseImageFilingEntity>().Where(row =>
            row.CaseId == caseId && !row.OwnsHash && row.ReleasedAtUtc == null && row.OverriddenAtUtc == null
            && hashes.Contains(row.Sha256) && !context.Set<CaseDocumentEntity>().Any(document =>
                document.CaseId == caseId && context.Set<DocumentVersionEntity>().Any(version =>
                    version.DocumentId == document.Id && version.Sha256 == row.Sha256
                    && version.CustodyStatus == DocumentCustodyStatus.Confirmed)))
            .ToArrayAsync(cancellationToken);
        foreach (var filing in abandoned.Concat(skips))
        {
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

    // Read from the Case's own documents and their versions. The occurrence
    // operation names the receipt of automatic evidence, including versions
    // made before reservations. Its 32-character receipt id starts at 46.
    // A kept pending copy still counts unless its receipt left this Case.
    private const string ReserveCaseImagesSql = """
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
          AND (v.IsCurrent = 1 OR v.IsLogicallyRemoved = 1 OR EXISTS (
              SELECT 1 FROM dbo.DocumentOccurrences AS photo
              WHERE photo.CaseId = @caseId AND photo.DocumentId = d.Id AND photo.SemanticRole = N'Image'))
          AND (v.CustodyStatus = N'Confirmed' OR
              (v.CustodyStatus = N'Pending' AND v.PendingContentStorageKey IS NOT NULL AND NOT EXISTS (
                  SELECT 1 FROM dbo.DocumentOccurrences AS o
                  WHERE o.CaseId = @caseId AND o.VersionId = v.Id AND o.OperationKey LIKE N'case-intake:%'
                    AND NOT EXISTS (
                        SELECT 1 FROM dbo.IntakeManualAssociations AS a
                        WHERE a.CaseId = @caseId AND a.IsActive = 1 AND a.IntakeReceiptId =
                            TRY_CONVERT(uniqueidentifier, STUFF(STUFF(STUFF(STUFF(
                                SUBSTRING(o.OperationKey, 46, 32), 21, 0, '-'), 17, 0, '-'), 13, 0, '-'), 9, 0, '-'))))));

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
