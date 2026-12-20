using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Reports;

namespace Pegasus.Infrastructure.Custody;

internal sealed class EfReportPrintPictureCandidates(
    IDbContextFactory<PegasusDbContext> factory, TimeProvider timeProvider) : IListReportPrintPictureCandidates
{
    private readonly DeferredVersionSet deferred = new(timeProvider, TimeSpan.FromDays(1));

    public void Defer(Guid versionId) => deferred.Defer(versionId);

    public async Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var now = timeProvider.GetUtcNow();
        var filedAfter = now - DocumentThumbnailCache.PlainIdleLifetime;
        var skipped = deferred.Current(now);
        var skippedIds = skipped.ToArray();
        var idleHours = CachedDocumentContentStore.IdleLifetime.TotalHours;
        var prefix = ReportPhotoPreparation.KeptPrefix;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var eligible = from version in db.Set<DocumentVersionEntity>().AsNoTracking()
            join occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking() on version.Id equals occurrence.VersionId
            join c in db.Cases.AsNoTracking() on occurrence.CaseId equals c.Id
            where occurrence.SemanticRole == DocumentSemanticRole.Image && occurrence.InReport
                && c.Principal.ReportImages
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed && version.IsCurrent && !version.IsLogicallyRemoved
                && version.CreatedAtUtc > filedAfter && !EF.Parameter(skippedIds).Contains(version.Id)
                && (version.MediaType == ReportImageEvidence.JpegContentType || version.MediaType == ReportImageEvidence.PngContentType
                    || version.MediaType == ReportImageEvidence.WebpContentType)
            let overview = db.Set<DocumentOccurrenceTagEntity>().Any(tag => tag.OccurrenceId == occurrence.Id && tag.TagId == ImageTagVocabulary.OverviewId)
            // A late write of an older variant can pass this count after an edit.
            // Different occurrences of a version can also count each other's
            // pictures. Anything hidden is prepared on the first report press.
            where db.Set<DocumentContentCacheEntryEntity>().Count(entry =>
                entry.DocumentVersionId == version.Id && entry.Variant.StartsWith(prefix)
                && entry.ExpiresAtUtc > now
                && (occurrence.PreparedAtUtc == null || entry.ExpiresAtUtc > occurrence.PreparedAtUtc.Value.AddHours(idleHours)))
                < (overview ? 2 : 1)
            orderby version.CreatedAtUtc descending, occurrence.Id
            select new
            {
                occurrence.Id, occurrence.CaseId, occurrence.DocumentId, occurrence.VersionId,
                occurrence.RotationDegrees, occurrence.CropLeft, occurrence.CropTop, occurrence.CropWidth, occurrence.CropHeight,
                version.Sha256, version.ContentLength, version.MediaType,
                Overview = overview
            };
        List<ReportPrintPictureCandidate> result = [];
        HashSet<(Guid, string)> seen = [];
        var offset = 0;
        var pageSize = Math.Max(maximumItems, 32);
        const int maximumPages = 4;
        for (var page = 0; page < maximumPages && result.Count < maximumItems; page++)
        {
            var rows = await eligible.Skip(offset).Take(pageSize).ToListAsync(cancellationToken);
            if (rows.Count == 0) break;
            offset += rows.Count;
            var ids = rows.Select(row => (Guid?)row.VersionId).Distinct().ToArray();
            var held = await db.Set<DocumentContentCacheEntryEntity>().AsNoTracking()
                .Where(entry => EF.Parameter(ids).Contains(entry.DocumentVersionId) && entry.ExpiresAtUtc > now
                    && entry.Variant.StartsWith(ReportPhotoPreparation.KeptPrefix))
                .Select(entry => new { entry.DocumentVersionId, entry.Variant }).ToListAsync(cancellationToken);
            var cached = held.ToLookup(row => row.DocumentVersionId, row => row.Variant);
            foreach (var row in rows)
            {
                if (skipped.Contains(row.VersionId)) continue;
                var crop = row.CropLeft is { } left && row.CropTop is { } top && row.CropWidth is { } width && row.CropHeight is { } height
                    ? new CaseAssetCrop(left, top, width, height) : CaseAssetCrop.Full;
                var rotation = (CaseAssetRotation)row.RotationDegrees;
                for (var index = 0; index < (row.Overview ? 2 : 1); index++)
                {
                    var slot = index == 1;
                    var variant = ReportPhotoPreparation.KeptVariant(row.Sha256, rotation, crop, slot ? ReportChrome.LeadSlotHeight : null);
                    if (cached[row.VersionId].Contains(variant) || !seen.Add((row.VersionId, variant))) continue;
                    result.Add(new(row.CaseId, row.DocumentId, row.VersionId, row.Sha256, row.ContentLength, row.MediaType, rotation, crop, slot));
                    if (result.Count == maximumItems) return result;
                }
            }
            if (rows.Count < pageSize) break;
        }
        return result;
    }
}

internal sealed class NoReportPrintPictureCandidates : IListReportPrintPictureCandidates
{
    public Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReportPrintPictureCandidate>>([]);

    public void Defer(Guid versionId) { }
}
