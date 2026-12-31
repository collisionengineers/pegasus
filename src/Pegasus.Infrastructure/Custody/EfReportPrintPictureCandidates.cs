using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Reports;

namespace Pegasus.Infrastructure.Custody;

internal sealed class EfReportPrintPictureCandidates(
    IDbContextFactory<PegasusDbContext> factory, TimeProvider timeProvider) : IListReportPrintPictureCandidates
{
    /// <summary>
    /// How long a look at every in-report image of the 30 days stands when it
    /// found no picture to prepare. That look reads each of those images and
    /// its kept pictures, so the looks until then read the recent ones alone.
    /// </summary>
    internal static readonly TimeSpan WholeLookInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How far back a look between two whole looks goes: the interval, and
    /// five minutes for a run that starts late and for the clock of the
    /// process that stamped the filing or the edit.
    /// </summary>
    internal static readonly TimeSpan RecentWindow = WholeLookInterval + TimeSpan.FromMinutes(5);

    private readonly DeferredVersionSet deferred = new(timeProvider, TimeSpan.FromDays(1));
    private readonly Lock gate = new();

    /// <summary>Until when the last whole look stands; null when the next look is a whole one.</summary>
    private DateTimeOffset? wholeLookStandsUntilUtc;

    private enum Look { Whole, Filed, Edited, MarkedOverview }

    public void Defer(Guid versionId) => deferred.Defer(versionId);

    public async Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var now = timeProvider.GetUtcNow();
        bool whole;
        lock (gate)
        {
            whole = wholeLookStandsUntilUtc is not { } until || now >= until;
        }
        var filedAfter = now - DocumentThumbnailCache.PlainIdleLifetime;
        var recentAfter = now - RecentWindow;
        var skipped = deferred.Current(now);
        var skippedIds = skipped.ToArray();
        var idleHours = CachedDocumentContentStore.IdleLifetime.TotalHours;
        var prefix = ReportPhotoPreparation.KeptPrefix;
        // One read of this many rows: the count below also lists images whose
        // pictures are kept, and they must not hide the ones behind them.
        var maximumRows = Math.Max(maximumItems, 32) * 4;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        List<Row> rows;
        if (whole)
        {
            rows = await Eligible(Look.Whole).ToListAsync(cancellationToken);
        }
        else
        {
            // What can have lost or never had its picture since the whole
            // look: an image filed, edited or marked Overview after it. Each
            // is a statement of its own so that it reads those rows alone.
            rows = await Eligible(Look.Filed).ToListAsync(cancellationToken);
            rows.AddRange(await Eligible(Look.Edited).ToListAsync(cancellationToken));
            rows.AddRange(await Eligible(Look.MarkedOverview).ToListAsync(cancellationToken));
            rows = [.. rows.DistinctBy(row => row.Id).OrderByDescending(row => row.CreatedAtUtc).ThenBy(row => row.Id)];
        }

        List<ReportPrintPictureCandidate> result = [];
        if (rows.Count > 0)
        {
            var ids = rows.Select(row => (Guid?)row.VersionId).Distinct().ToArray();
            var held = await db.Set<DocumentContentCacheEntryEntity>().AsNoTracking()
                .Where(entry => EF.Parameter(ids).Contains(entry.DocumentVersionId) && entry.ExpiresAtUtc > now
                    && entry.Variant.StartsWith(ReportPhotoPreparation.KeptPrefix))
                .Select(entry => new { entry.DocumentVersionId, entry.Variant }).ToListAsync(cancellationToken);
            result = Missing(rows, held.ToLookup(row => row.DocumentVersionId, row => row.Variant), skipped, maximumItems);
        }
        if (whole)
        {
            lock (gate)
            {
                // Work found: the next look is a whole one too, until a whole
                // look finds none.
                wholeLookStandsUntilUtc = result.Count == 0 ? now + WholeLookInterval : null;
            }
        }
        return result;

        IQueryable<Row> Eligible(Look look)
        {
            IQueryable<DocumentVersionEntity> versions = db.Set<DocumentVersionEntity>().AsNoTracking();
            IQueryable<DocumentOccurrenceEntity> occurrences = db.Set<DocumentOccurrenceEntity>().AsNoTracking();
            if (look == Look.Filed)
            {
                versions = versions.Where(version => version.CreatedAtUtc > recentAfter);
            }
            else if (look == Look.Edited)
            {
                // A rotation, a crop, and an image put in the report that has
                // no picture, stamp it.
                occurrences = occurrences.Where(occurrence => occurrence.PreparedAtUtc > recentAfter);
            }
            else if (look == Look.MarkedOverview)
            {
                occurrences = occurrences.Where(occurrence => db.Set<DocumentOccurrenceTagEntity>().Any(tag =>
                    tag.OccurrenceId == occurrence.Id && tag.TagId == ImageTagVocabulary.OverviewId
                    && tag.AppliedAtUtc > recentAfter));
            }
            return (from version in versions
                join occurrence in occurrences on version.Id equals occurrence.VersionId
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
                select new Row
                {
                    Id = occurrence.Id, CaseId = occurrence.CaseId, DocumentId = occurrence.DocumentId, VersionId = occurrence.VersionId,
                    RotationDegrees = occurrence.RotationDegrees, CropLeft = occurrence.CropLeft, CropTop = occurrence.CropTop,
                    CropWidth = occurrence.CropWidth, CropHeight = occurrence.CropHeight,
                    Sha256 = version.Sha256, ContentLength = version.ContentLength, MediaType = version.MediaType,
                    CreatedAtUtc = version.CreatedAtUtc, Overview = overview
                }).Take(maximumRows);
        }
    }

    /// <summary>The pictures the rows still lack, in the rows' order, up to <paramref name="maximumItems"/>.</summary>
    private static List<ReportPrintPictureCandidate> Missing(
        List<Row> rows, ILookup<Guid?, string> cached, HashSet<Guid> skipped, int maximumItems)
    {
        List<ReportPrintPictureCandidate> result = [];
        HashSet<(Guid, string)> seen = [];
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
        return result;
    }

    /// <summary>One in-report image the count lists, with what names its print pictures.</summary>
    private sealed class Row
    {
        public Guid Id { get; init; }
        public Guid CaseId { get; init; }
        public Guid DocumentId { get; init; }
        public Guid VersionId { get; init; }
        public short RotationDegrees { get; init; }
        public decimal? CropLeft { get; init; }
        public decimal? CropTop { get; init; }
        public decimal? CropWidth { get; init; }
        public decimal? CropHeight { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public long ContentLength { get; init; }
        public string MediaType { get; init; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; init; }
        public bool Overview { get; init; }
    }
}

internal sealed class NoReportPrintPictureCandidates : IListReportPrintPictureCandidates
{
    public Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReportPrintPictureCandidate>>([]);

    public void Defer(Guid versionId) { }
}
