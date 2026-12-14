using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

internal sealed partial class EfDocumentCustodyStore
{
    /// <summary>
    /// Call under the Case or Triage mutation lock, after authority and document
    /// replay checks, before any remote write. The caller owns the transaction
    /// and retries it from the start on contention. The returned rows are
    /// tracked so the writer can bind the VersionId in the document save.
    /// A queue that commits first must resume under the same operation keys.
    /// </summary>
    internal static async Task<Dictionary<string, CaseImageFilingEntity>> ReserveCaseImagesAsync(
        PegasusDbContext context,
        Guid caseId,
        IEnumerable<CaseImageCandidate> candidates,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var images = CaseImageFiling.Prepare(candidates);
        if (images.Count == 0)
        {
            return new(StringComparer.Ordinal);
        }
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Case image custody requires the writer's transaction.");
        }

        var rows = await context.Set<CaseImageFilingEntity>()
            .FromSqlRaw(ReserveCaseImagesSql,
                new SqlParameter("@caseId", SqlDbType.UniqueIdentifier) { Value = caseId },
                new SqlParameter("@images", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(images) },
                new SqlParameter("@now", SqlDbType.DateTimeOffset) { Value = now },
                new SqlParameter("@jpeg", SqlDbType.NVarChar, 128) { Value = InstructionEvidenceImages.JpegMediaType },
                new SqlParameter("@png", SqlDbType.NVarChar, 128) { Value = InstructionEvidenceImages.PngMediaType })
            .AsTracking()
            .ToArrayAsync(cancellationToken);
        if (rows.Length != images.Count)
        {
            // A pending version or an earlier batch without a confirmed
            // version cannot justify a terminal skip. Roll back this batch.
            throw new DbUpdateConcurrencyException("Another filing of the Case image is awaiting custody.");
        }

        var decisions = rows.ToDictionary(row => row.OperationKey, StringComparer.Ordinal);
        foreach (var image in images)
        {
            if (!decisions.TryGetValue(image.OperationKey, out var decision)
                || !image.Matches(decision.Sha256, decision.IntakeAssetId, decision.StagedReceiptId)
                || decision.ReleasedAtUtc.HasValue)
            {
                throw new InvalidOperationException("The Case image filing no longer matches the requested operation.");
            }
            decision.IntakeAssetId ??= image.IntakeAssetId;
        }
        return decisions;
    }

    // A later full-size original advances the same occurrence. Use its role
    // for a superseded version that no occurrence names. Where an occurrence
    // still names the version, only that occurrence's role counts.
    private const string ReserveCaseImagesSql = """
        DECLARE @incoming TABLE (
            OperationKey nvarchar(256) PRIMARY KEY, Sha256 nchar(64) NOT NULL,
            IntakeAssetId uniqueidentifier NULL, StagedReceiptId uniqueidentifier NULL, FirstForHash bit NOT NULL);
        INSERT @incoming
        SELECT OperationKey, Sha256, IntakeAssetId, StagedReceiptId, FirstForHash
        FROM OPENJSON(@images) WITH (
            OperationKey nvarchar(256), Sha256 nchar(64), IntakeAssetId uniqueidentifier,
            StagedReceiptId uniqueidentifier, FirstForHash bit);

        DECLARE @stored TABLE (Sha256 nchar(64) PRIMARY KEY, Confirmed bit NOT NULL);
        INSERT @stored
        SELECT i.Sha256, MAX(CASE WHEN v.CustodyStatus = N'Confirmed' THEN 1 ELSE 0 END)
        FROM @incoming AS i
        JOIN dbo.DocumentVersions AS v ON v.Sha256 = i.Sha256
        JOIN dbo.CaseDocuments AS d ON d.Id = v.DocumentId AND d.CaseId = @caseId
        WHERE i.FirstForHash = 1
          AND v.MediaType IN (@jpeg, @png)
          AND v.CustodyStatus IN (N'Confirmed', N'Pending')
          AND EXISTS (
              SELECT 1 FROM dbo.DocumentOccurrences AS o
              WHERE o.CaseId = @caseId AND o.DocumentId = v.DocumentId AND o.SemanticRole = N'Image'
                AND (o.VersionId = v.Id OR NOT EXISTS (
                    SELECT 1 FROM dbo.DocumentOccurrences AS named
                    WHERE named.CaseId = @caseId AND named.DocumentId = v.DocumentId AND named.VersionId = v.Id)))
        GROUP BY i.Sha256;

        INSERT dbo.CaseImageFilings
            (Id, CaseId, OperationKey, Sha256, IntakeAssetId, StagedReceiptId, OwnsHash, RecordedAtUtc)
        SELECT NEWID(), @caseId, i.OperationKey, i.Sha256, i.IntakeAssetId, i.StagedReceiptId,
               CASE WHEN held.Sha256 IS NULL AND owner.Id IS NULL THEN i.FirstForHash ELSE 0 END, @now
        FROM @incoming AS i
        LEFT JOIN @stored AS held ON held.Sha256 = i.Sha256
        LEFT JOIN dbo.CaseImageFilings AS owner
            ON owner.CaseId = @caseId AND owner.Sha256 = i.Sha256 AND owner.OwnsHash = 1
        LEFT JOIN dbo.DocumentVersions AS owned ON owned.Id = owner.VersionId
        WHERE NOT EXISTS (
            SELECT 1 FROM dbo.CaseImageFilings AS prior
            WHERE prior.CaseId = @caseId AND prior.OperationKey = i.OperationKey)
          AND (held.Confirmed = 1 OR owned.CustodyStatus = N'Confirmed'
               OR (held.Sha256 IS NULL AND owner.Id IS NULL));

        SELECT filing.*
        FROM @incoming AS i
        JOIN dbo.CaseImageFilings AS filing
            ON filing.CaseId = @caseId AND filing.OperationKey = i.OperationKey;
        """;
}
