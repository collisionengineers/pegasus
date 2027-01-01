using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Reports;

namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// The versions the Worker's thumbnail sweep makes thumbnails for:
/// confirmed, current image versions filed within the plain thumbnail's idle
/// lifetime that have no live plain thumbnail, newest first; then the saved
/// rotation and crop of an image occurrence, under its own variant, that has
/// no live thumbnail of that variant, for a version filed within the prepared
/// thumbnail's idle lifetime.
/// </summary>
/// <remarks>
/// A version whose thumbnail could not be made (a format the renderer does
/// not decode, or a read that failed for now) is deferred: this process does
/// not list it again for <see cref="DeferInterval"/>, so it cannot take a
/// place in every run ahead of newer photographs (<see cref="DeferredVersionSet"/>).
/// A made thumbnail leaves the candidate set by itself and is not remembered.
/// A version older than the lifetime is left
/// to its first view, so an expired thumbnail is not made again for nobody.
/// A saved rotation and crop is listed only while its version was filed within
/// the prepared thumbnail's own idle lifetime, and for that lifetime after it
/// was filed on the Case, which is as long as the thumbnail made for it lives
/// unviewed, so it is made once ahead of its first view and not again for
/// nobody. The plain thumbnails are listed first and
/// fill the run before any saved variant does.
/// Every image, or every Word version, of the lifetime is looked at when a
/// <see cref="WholeLook"/> is due; the looks between read only the versions
/// filed within <see cref="WholeLook.RecentWindow"/>. A whole look that lists
/// something is followed by another.
/// </remarks>
internal sealed class EfDocumentThumbnailCandidates(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    TimeProvider timeProvider) : IListDocumentThumbnailCandidates
{
    private static readonly TimeSpan DeferInterval = TimeSpan.FromDays(1);

    private readonly DeferredVersionSet deferred = new(timeProvider, DeferInterval);
    private readonly WholeLook wholeImageLook = new();
    private readonly WholeLook wholeWordLook = new();

    /// <summary>The Word versions Box was still making the rendering of, tried once more.</summary>
    private readonly Lock retryGate = new();
    private readonly HashSet<Guid> retrying = [];

    /// <summary>
    /// A version is returned when it has no live plain thumbnail or, filed
    /// within the prepared thumbnail's idle lifetime, has an image occurrence
    /// with a saved rotation or crop. An occurrence counts from the time it
    /// was recorded on the Case (filing an image copies the preparation of
    /// Image Intake onto the Case, so the filing is when its variant is first
    /// wanted), and is left out in SQL when a prepared thumbnail (other than
    /// the original content, which filing and any read publish to the same
    /// table) was written since that time; an edit after the filing is left to
    /// the page's own redraw. Versions with no plain thumbnail come first,
    /// newest first, so the plain thumbnails fill the run before any saved
    /// variant does.
    /// </summary>
    /// <remarks>
    /// The first statement reads only the identity and filing time of the
    /// versions waiting: those filed within the plain thumbnail's idle
    /// lifetime that have no live plain thumbnail, and those filed within the
    /// prepared thumbnail's idle lifetime that have an occurrence waiting,
    /// in their order and with no row limit, so each version's plain thumbnail
    /// is looked for once and a tick with nothing to make ends there. The run
    /// then takes them a page at a time, and reads the Case, the
    /// content, the saved rotations and the cached variants of that page's
    /// versions alone, by their identities. The cached variants are compared
    /// in memory, because the token is formatted by Core and not by SQL; rows
    /// that give nothing there (and the deferred ones) are replaced by the
    /// next rows in order, so the run is filled while candidates remain.
    /// </remarks>
    public async Task<IReadOnlyList<DocumentThumbnailCandidate>> ListAsync(
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var now = timeProvider.GetUtcNow();
        var whole = wholeImageLook.IsDue(now);
        var listed = await ListAsync(whole, maximumItems, now, cancellationToken);
        if (whole && listed.Count == 0)
        {
            wholeImageLook.Stand(now);
        }
        return listed;
    }

    private async Task<List<DocumentThumbnailCandidate>> ListAsync(
        bool whole,
        int maximumItems,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var skipped = deferred.Current(now);
        // Each half of the statement carries one lower bound on the filing
        // time: given two, SQL Server seeks on the earlier and reads every row
        // between them. The recent window lies inside both lifetimes.
        var recentAfter = now - WholeLook.RecentWindow;
        var savedAfter = now - DocumentThumbnailCache.PreparedIdleLifetime;
        var plainFiledAfter = whole ? now - DocumentThumbnailCache.PlainIdleLifetime : recentAfter;
        var savedFiledAfter = whole ? savedAfter : recentAfter;
        var preparedIdleHours = DocumentThumbnailCache.PreparedIdleLifetime.TotalHours;
        var plainVariant = DocumentThumbnailCache.Variant;
        var originalVariant = CachedDocumentContentStore.OriginalVariant;
        var printPrefix = ReportPhotoPreparation.KeptPrefix;
        const long maximumLength = ImageThumbnailRendering.MaximumSourceBytes;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var wanting =
            from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            where occurrence.SemanticRole == DocumentSemanticRole.Image
                && (occurrence.RotationDegrees != 0 || occurrence.CropLeft != null)
                && occurrence.RecordedAtUtc > savedAfter
                // A prepared thumbnail written since the filing is the one this
                // occurrence is waiting for (a write gives it the idle lifetime
                // from that moment); a later edit is left to the page's redraw.
                && !db.Set<DocumentContentCacheEntryEntity>().Any(entry =>
                    entry.DocumentVersionId == occurrence.VersionId
                    && entry.Variant != plainVariant
                    && entry.Variant != originalVariant
                    // A report's print picture of the version is no thumbnail.
                    && !entry.Variant.StartsWith(printPrefix)
                    && entry.ExpiresAtUtc > occurrence.RecordedAtUtc.AddHours(preparedIdleHours))
            select occurrence;
        var images =
            from version in db.Set<DocumentVersionEntity>().AsNoTracking()
            where version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && version.IsCurrent
                && !version.IsLogicallyRemoved
                && version.ContentLength > 0
                && version.ContentLength <= maximumLength
                && EF.Functions.Like(version.MediaType, "image/%")
                && !EF.Functions.Like(version.MediaType, "image/svg%")
            select version;
        var withoutPlain =
            from version in images
            where version.CreatedAtUtc > plainFiledAfter
                && !db.Set<DocumentContentCacheEntryEntity>().Any(entry =>
                    entry.DocumentVersionId == version.Id
                    && entry.Variant == plainVariant
                    && entry.ExpiresAtUtc > now)
            select new ThumbnailKey
            {
                VersionId = version.Id,
                CreatedAtUtc = version.CreatedAtUtc,
                HasPlain = 0,
                Recent = version.CreatedAtUtc > savedAfter ? 1 : 0
            };
        // Started from the versions filed within the prepared thumbnail's idle
        // lifetime, whose occurrences are reached by their version.
        var savedWanting =
            from version in images
            where version.CreatedAtUtc > savedFiledAfter
                && wanting.Any(occurrence => occurrence.VersionId == version.Id)
            select new ThumbnailKey
            {
                VersionId = version.Id,
                CreatedAtUtc = version.CreatedAtUtc,
                HasPlain = 1,
                Recent = 1
            };
        var keys = await withoutPlain
            .Concat(savedWanting)
            .TagWith(whole ? "Thumbnail sweep: whole" : "Thumbnail sweep: recent")
            .OrderBy(key => key.HasPlain)
            .ThenByDescending(key => key.CreatedAtUtc)
            .ThenBy(key => key.VersionId)
            .ToListAsync(cancellationToken);

        // A version with no plain thumbnail and a saved variant waiting is read
        // by both parts; it keeps its first place, with no plain thumbnail.
        var once = new HashSet<Guid>();
        List<ThumbnailKey> ordered = [];
        foreach (var key in keys)
        {
            if (once.Add(key.VersionId))
            {
                ordered.Add(key);
            }
        }

        // Deferred versions are skipped here rather than sent to SQL: each
        // page takes enough rows to fill the run past every one of them.
        List<DocumentThumbnailCandidate> listed = [];
        var seen = new HashSet<(Guid VersionId, string Variant)>();
        var offset = 0;
        while (listed.Count < maximumItems)
        {
            var take = maximumItems - listed.Count + skipped.Count;
            var page = ordered.Skip(offset).Take(take).ToArray();
            offset += page.Length;
            var rows = await ReadPageAsync(
                db, wanting, page, skipped, plainVariant, originalVariant, now, cancellationToken);
            // A page holds every version without a plain thumbnail before any
            // other, so its plain candidates come ahead of its saved variants.
            foreach (var row in rows)
            {
                if (listed.Count >= maximumItems)
                {
                    return listed;
                }
                if (!row.HasPlain)
                {
                    listed.Add(new DocumentThumbnailCandidate(
                        row.CaseId,
                        row.DocumentId,
                        row.VersionId,
                        row.Sha256,
                        row.ContentLength,
                        row.MediaType));
                }
            }
            foreach (var row in rows)
            {
                foreach (var saved in row.Saved)
                {
                    if (listed.Count >= maximumItems)
                    {
                        return listed;
                    }
                    var rotation = (CaseAssetRotation)saved.RotationDegrees;
                    CaseAssetCrop? crop = saved.CropLeft is { } left
                        && saved.CropTop is { } top
                        && saved.CropWidth is { } width
                        && saved.CropHeight is { } height
                            ? new(left, top, width, height)
                            : null;
                    var variant = CaseDocumentThumbnails.VariantToken(rotation, crop);
                    if (string.Equals(variant, plainVariant, StringComparison.Ordinal)
                        || row.Cached.Contains(variant)
                        || !seen.Add((row.VersionId, variant)))
                    {
                        continue;
                    }
                    listed.Add(new DocumentThumbnailCandidate(
                        row.CaseId,
                        row.DocumentId,
                        row.VersionId,
                        row.Sha256,
                        row.ContentLength,
                        row.MediaType,
                        rotation,
                        crop));
                }
            }
            if (page.Length < take)
            {
                break;
            }
        }
        return listed;
    }

    /// <summary>
    /// The rows of one page, in its order, for the versions in it that are not
    /// deferred: the Case and the content of each, by its identity; the saved
    /// rotations and crops still waiting, only for those filed within the
    /// prepared thumbnail's idle lifetime; and the live cached variants, only
    /// for those with a saved rotation or crop. A version no longer held is
    /// left out, as a row that gives nothing.
    /// </summary>
    private static async Task<List<ThumbnailRow>> ReadPageAsync(
        PegasusDbContext db,
        IQueryable<DocumentOccurrenceEntity> wanting,
        ThumbnailKey[] page,
        HashSet<Guid> skipped,
        string plainVariant,
        string originalVariant,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ids = page
            .Where(key => !skipped.Contains(key.VersionId))
            .Select(key => key.VersionId)
            .ToArray();
        if (ids.Length == 0)
        {
            return [];
        }
        var versions = await (
                from version in db.Set<DocumentVersionEntity>().AsNoTracking()
                join document in db.Set<CaseDocumentEntity>().AsNoTracking()
                    on version.DocumentId equals document.Id
                where EF.Parameter(ids).Contains(version.Id)
                select new
                {
                    document.CaseId,
                    version.DocumentId,
                    VersionId = version.Id,
                    version.Sha256,
                    version.ContentLength,
                    version.MediaType
                })
            .ToDictionaryAsync(row => row.VersionId, cancellationToken);

        var recent = page
            .Where(key => key.Recent == 1 && versions.ContainsKey(key.VersionId))
            .Select(key => key.VersionId)
            .ToArray();
        List<SavedPreparation> saved = [];
        if (recent.Length > 0)
        {
            saved = await wanting
                .Where(occurrence => EF.Parameter(recent).Contains(occurrence.VersionId))
                .OrderBy(occurrence => occurrence.Id)
                .Select(occurrence => new SavedPreparation(
                    occurrence.VersionId,
                    occurrence.RotationDegrees,
                    occurrence.CropLeft,
                    occurrence.CropTop,
                    occurrence.CropWidth,
                    occurrence.CropHeight))
                .ToListAsync(cancellationToken);
        }

        var withSaved = saved
            .Select(item => (Guid?)item.VersionId)
            .Distinct()
            .ToArray();
        List<CachedVariant> cachedRows = [];
        if (withSaved.Length > 0)
        {
            cachedRows = await db.Set<DocumentContentCacheEntryEntity>().AsNoTracking()
                .Where(entry => entry.DocumentVersionId != null
                    && EF.Parameter(withSaved).Contains(entry.DocumentVersionId)
                    && entry.Variant != plainVariant
                    && entry.Variant != originalVariant
                    && entry.ExpiresAtUtc > now)
                .Select(entry => new CachedVariant(entry.DocumentVersionId, entry.Variant))
                .ToListAsync(cancellationToken);
        }

        var savedByVersion = saved.ToLookup(item => item.VersionId);
        var cached = cachedRows.ToLookup(entry => entry.VersionId, entry => entry.Variant);
        List<ThumbnailRow> rows = [];
        foreach (var key in page)
        {
            if (versions.TryGetValue(key.VersionId, out var held))
            {
                rows.Add(new ThumbnailRow(
                    held.CaseId,
                    held.DocumentId,
                    held.VersionId,
                    held.Sha256,
                    held.ContentLength,
                    held.MediaType,
                    key.HasPlain == 1,
                    savedByVersion[key.VersionId],
                    cached[key.VersionId]));
            }
        }
        return rows;
    }

    /// <summary>
    /// The one Word version to make a rendering for. Driven from the versions
    /// filed within the rendering's idle lifetime (the plain thumbnail's, 30
    /// days): confirmed, current, unremoved, held in Box by both identifiers,
    /// within the admitted length, named as Word by its media type or by its
    /// <c>.doc</c> or <c>.docx</c> name where it arrived as
    /// <c>application/octet-stream</c>, with no live PDF rendering, newest
    /// first. One occurrence of the Case's is named, the one a viewer opens it
    /// by. A version Box was still making the rendering of at the last
    /// attempt comes first, once, while it still qualifies.
    /// </summary>
    public async Task<DocumentWordCandidate?> ListWordAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var whole = wholeWordLook.IsDue(now);
        var filedAfter = now - DocumentThumbnailCache.PlainIdleLifetime;
        var renditionVariant = CaseDocumentPreviews.RenditionVariant;
        const long maximumLength = IntakeEnvelopeLimits.MaximumContentLength;

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // One lower bound on the filing time, as the thumbnails' statement has.
        IQueryable<WordRow> Waiting(DateTimeOffset after) =>
            from version in db.Set<DocumentVersionEntity>().AsNoTracking()
            join document in db.Set<CaseDocumentEntity>().AsNoTracking()
                on version.DocumentId equals document.Id
            join occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                on version.Id equals occurrence.VersionId
            where version.CustodyStatus == DocumentCustodyStatus.Confirmed
                && version.IsCurrent
                && !version.IsLogicallyRemoved
                && version.CreatedAtUtc > after
                && version.BoxFileId != null
                && version.BoxVersionId != null
                && version.ContentLength > 0
                && version.ContentLength <= maximumLength
                && occurrence.DocumentId == version.DocumentId
                && occurrence.CaseId == document.CaseId
                && (EF.Functions.Like(version.MediaType, IntakeUploadFilePolicy.DocxMediaType + "%")
                    || EF.Functions.Like(version.MediaType, IntakeUploadFilePolicy.DocMediaType + "%")
                    || (EF.Functions.Like(version.MediaType, "application/octet-stream%")
                        && (EF.Functions.Like(version.FileName, "%.doc")
                            || EF.Functions.Like(version.FileName, "%.docx"))))
                && !db.Set<DocumentContentCacheEntryEntity>().Any(entry =>
                    entry.DocumentVersionId == version.Id
                    && entry.Variant == renditionVariant
                    && entry.ExpiresAtUtc > now)
            orderby version.CreatedAtUtc descending, version.Id, occurrence.Ordinal, occurrence.Id
            select new WordRow
            {
                CaseId = document.CaseId,
                OccurrenceId = occurrence.Id,
                DocumentId = version.DocumentId,
                VersionId = version.Id,
                FileName = version.FileName,
                MediaType = version.MediaType,
                Sha256 = version.Sha256,
                ContentLength = version.ContentLength
            };

        Guid? retry;
        lock (retryGate)
        {
            retry = retrying.Count == 0 ? null : retrying.First();
        }
        if (retry is { } retryId)
        {
            var again = await Waiting(filedAfter).Where(row => row.VersionId == retryId).FirstOrDefaultAsync(cancellationToken);
            if (again is not null && IsWord(again.MediaType, again.FileName))
            {
                return Candidate(again.CaseId, again.OccurrenceId, again.DocumentId, again.VersionId,
                    again.FileName, again.MediaType, again.Sha256, again.ContentLength, isRetry: true);
            }
            // No longer eligible (rendered since, replaced or removed): the
            // retry is over.
            lock (retryGate)
            {
                retrying.Remove(retryId);
            }
        }

        // Deferred versions are skipped here rather than sent to SQL: each
        // page asks for enough rows to reach past every one of them.
        var looked = Waiting(whole ? filedAfter : now - WholeLook.RecentWindow)
            .TagWith(whole ? "Word rendering sweep: whole" : "Word rendering sweep: recent");
        var skipped = deferred.Current(now);
        var seen = new HashSet<Guid>();
        const int fresh = 20;
        var offset = 0;
        while (true)
        {
            var take = fresh + skipped.Count;
            var page = await looked.Skip(offset).Take(take).ToArrayAsync(cancellationToken);
            offset += page.Length;
            foreach (var row in page)
            {
                if (skipped.Contains(row.VersionId)
                    || !seen.Add(row.VersionId)
                    || !IsWord(row.MediaType, row.FileName))
                {
                    continue;
                }
                return Candidate(row.CaseId, row.OccurrenceId, row.DocumentId, row.VersionId,
                    row.FileName, row.MediaType, row.Sha256, row.ContentLength, isRetry: false);
            }
            if (page.Length < take)
            {
                if (whole)
                {
                    wholeWordLook.Stand(now);
                }
                return null;
            }
        }
    }

    public void RetryWord(Guid versionId)
    {
        lock (retryGate)
        {
            retrying.Add(versionId);
        }
    }

    public void Defer(Guid versionId)
    {
        lock (retryGate)
        {
            retrying.Remove(versionId);
        }
        deferred.Defer(versionId);
    }

    private static bool IsWord(string mediaType, string fileName) =>
        CaseDocumentPreviews.KindOf(mediaType, fileName) == CaseDocumentPreviewKind.WordAsPdf;

    private static DocumentWordCandidate Candidate(
        Guid caseId, Guid occurrenceId, Guid documentId, Guid versionId,
        string fileName, string mediaType, string sha256, long contentLength, bool isRetry) =>
        new(caseId, occurrenceId, documentId, versionId, fileName, mediaType, sha256, contentLength, isRetry);

    /// <summary>A version waiting for a thumbnail, as the first statement reads it.</summary>
    private sealed class ThumbnailKey
    {
        public Guid VersionId { get; init; }

        public DateTimeOffset CreatedAtUtc { get; init; }

        /// <summary>0 for a version with no live plain thumbnail, 1 for one read for a saved variant alone.</summary>
        public int HasPlain { get; init; }

        /// <summary>1 for a version filed within the prepared thumbnail's idle lifetime, 0 otherwise.</summary>
        public int Recent { get; init; }
    }

    /// <summary>A Word version waiting for a rendering, with the occurrence a viewer opens it by.</summary>
    private sealed class WordRow
    {
        public Guid CaseId { get; init; }

        public Guid OccurrenceId { get; init; }

        public Guid DocumentId { get; init; }

        public Guid VersionId { get; init; }

        public string FileName { get; init; } = string.Empty;

        public string MediaType { get; init; } = string.Empty;

        public string Sha256 { get; init; } = string.Empty;

        public long ContentLength { get; init; }
    }

    /// <summary>A saved rotation and crop of one image occurrence, still waiting for its thumbnail.</summary>
    private sealed record SavedPreparation(
        Guid VersionId,
        short RotationDegrees,
        decimal? CropLeft,
        decimal? CropTop,
        decimal? CropWidth,
        decimal? CropHeight);

    /// <summary>A live cached variant of a version, other than its plain thumbnail and its content.</summary>
    private sealed record CachedVariant(Guid? VersionId, string Variant);

    /// <summary>One version of a page, with what the run needs to list it.</summary>
    private sealed record ThumbnailRow(
        Guid CaseId,
        Guid DocumentId,
        Guid VersionId,
        string Sha256,
        long ContentLength,
        string MediaType,
        bool HasPlain,
        IEnumerable<SavedPreparation> Saved,
        IEnumerable<string> Cached);
}

/// <summary>
/// The candidate list of a profile with no thumbnail cache: nothing, because
/// a thumbnail made there would not be kept for its first view.
/// </summary>
public sealed class NoDocumentThumbnailCandidates : IListDocumentThumbnailCandidates
{
    public Task<IReadOnlyList<DocumentThumbnailCandidate>> ListAsync(
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        return Task.FromResult<IReadOnlyList<DocumentThumbnailCandidate>>([]);
    }

    public Task<DocumentWordCandidate?> ListWordAsync(CancellationToken cancellationToken) =>
        Task.FromResult<DocumentWordCandidate?>(null);

    public void RetryWord(Guid versionId)
    {
    }

    public void Defer(Guid versionId)
    {
    }
}
