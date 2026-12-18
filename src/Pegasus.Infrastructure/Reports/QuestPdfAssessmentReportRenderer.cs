using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Custody;
using QuestPDF.Fluent;
using SkiaSharp;

namespace Pegasus.Infrastructure.Reports;

/// <summary>
/// The one <see cref="IAssessmentReportRenderer"/> adapter: lays
/// the accepted snapshot out with QuestPDF on embedded fonts, returns the
/// bytes with their SHA-256, page count, template and engine versions, and
/// fails closed on anything the snapshot does not supply in a printable form.
/// </summary>
internal sealed partial class QuestPdfAssessmentReportRenderer(
    ReportRenderGate gate,
    IMemoryCache cache,
    ILogger<QuestPdfAssessmentReportRenderer>? logger = null) : IAssessmentReportRenderer
{
    // 1 while the process's one writer of kept print pictures is running.
    private int keeping;

    /// <summary>How many prepared signatures are kept: the most recently prepared.</summary>
    internal const int SignatureCapacity = 16;

    /// <summary>
    /// How many photos one render has open at once (the bounded two-at-a-time
    /// read-ahead). Two, fixed: one photo's blob read overlaps
    /// the other's decode, and on a two-core plan both decode together. Not the
    /// processor count, so the memory bound is the same on every host. Each
    /// photo in flight holds its source bytes (a few MB), the decoded bitmap (a,
    /// 12 MP source decoded at half scale for a 2000 px page is 12 MB; a tight
    /// crop forces the whole 48 MB) and the output bitmap (up to 16 MB): about
    /// 60 MB for two ordinary photos and about 150 MB at worst. The gate admits
    /// one render at a time, so that is the image memory of the render in
    /// progress. Beyond it, the process holds at most one earlier report's
    /// finished pictures while they are written to the content cache.
    /// </summary>
    internal const int ImagesPreparedAtOnce = 2;

    private readonly ReportRenderGate gate = gate ?? throw new ArgumentNullException(nameof(gate));

    private readonly IMemoryCache cache = cache ?? throw new ArgumentNullException(nameof(cache));

    // The process has one IMemoryCache and it has no size limit, so the
    // renderer bounds its own entries: the keys it kept, oldest first.
    private readonly Lock signatureGate = new();

    private readonly Queue<SignatureKey> keptSignatures = new();

    // A private key type, so no other IMemoryCache user can collide with an entry.
    private readonly record struct SignatureKey(string Sha256);

    public string EngineVersion { get; } =
        $"QuestPDF/{typeof(QuestPDF.Settings).Assembly.GetName().Version}";

    public async Task<RenderedReportArtifact> RenderAsync(
        AssessmentReportSnapshot snapshot,
        CaseReportArtifactKind kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ReportResources.RegisterFonts();
        var fileName = kind switch
        {
            CaseReportArtifactKind.FeeNote => Named(snapshot, "fee_note"),
            CaseReportArtifactKind.ImagePack => Named(snapshot, "images"),
            CaseReportArtifactKind.AssessmentReport => Named(snapshot, "report"),
            // The Principal's own invoice is named for the claim it bills,
            // not for Our Ref, and refused before rendering when the
            // snapshot cannot print one.
            CaseReportArtifactKind.PrincipalInvoice => UlaInvoiceLayout.FileName(snapshot),
            _ => throw new ReportRenderRejectedException($"Unsupported report artifact kind '{kind}'."),
        };
        var pageCount = new PageCountProbe();
        var pdf = await gate.RunAsync(token => RenderPdfAsync(snapshot, kind, pageCount, token), cancellationToken)
            .ConfigureAwait(false);
        return Artifact(fileName, pdf, pageCount.Count);
    }

    /// <summary>A Collision Engineers document's name: Our Ref, then what the document is.</summary>
    private static string Named(AssessmentReportSnapshot snapshot, string suffix) =>
        $"{ReportChrome.Slug(snapshot.OurReference)}_{suffix}.pdf";

    /// <summary>
    /// Prepares the images, at most <see cref="ImagesPreparedAtOnce"/> source
    /// images in memory at a time, then lays the document out. The token is
    /// the gate's: cancelled when the caller stops waiting, and checked
    /// between images so an abandoned render stops instead of running on.
    /// </summary>
    private async Task<byte[]> RenderPdfAsync(
        AssessmentReportSnapshot snapshot,
        CaseReportArtifactKind kind,
        PageCountProbe pageCount,
        CancellationToken cancellationToken)
    {
        PreparedReportImages images;
        using (var reportPhotos = DocumentReadTelemetry.StartReportPhase("report.photos.prepare"))
        using (var previewPhotos = reportPhotos is null
            ? DocumentReadTelemetry.StartPreviewPhase("report.photos.prepare") : null)
        {
            var timing = reportPhotos ?? previewPhotos?.Activity;
            var counts = reportPhotos is null ? null : new DocumentReadTelemetry.PhotoCounts();
            timing?.SetCustomProperty("report.photo.counts", counts);
            try
            {
                images = await PrepareAsync(snapshot, kind, timing, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                timing?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
                throw;
            }
            finally
            {
                if (counts is not null)
                {
                    timing!.SetTag("photo.cache_hits", counts.Hits);
                    timing.SetTag("photo.cache_misses", counts.Misses);
                    timing.SetTag("photo.kept_hits", counts.KeptHits);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var document = AssessmentReportLayout.Compose(snapshot, kind, images, pageCount);
        using var reportPdf = DocumentReadTelemetry.StartReportPhase("report.pdf.generate");
        using var previewPdf = reportPdf is null ? DocumentReadTelemetry.StartPreviewPhase("report.pdf.generate") : null;
        var generating = reportPdf ?? previewPdf?.Activity;
        try { return document.GeneratePdf(); }
        catch { generating?.SetStatus(System.Diagnostics.ActivityStatusCode.Error); throw; }
    }

    /// <summary>
    /// The images one artifact prints. The report leads page 1 with the
    /// Overview and prints it again first on the image pages, ahead of the
    /// Close-up; the image pack prints every
    /// image in the grid. Full page applies to every image on the image pages,
    /// the Overview among them, and never to page 1's slot. At most
    /// <see cref="ImagesPreparedAtOnce"/> images are open at a time, each let
    /// go once it is prepared, and each prints in its own place whatever order
    /// they finish in; the Overview is opened once and prepared for both its
    /// slot and the image pages. A picture the content cache already keeps for
    /// an image is printed as it is, an image whose pictures are all kept is
    /// not opened, and those made here are kept for the next render (by
    /// version, rotation, crop and size). A report generated without vehicle images
    /// opens none: it has no lead and no image pages, and its image pack still
    /// prints every image.
    /// </summary>
    private async Task<PreparedReportImages> PrepareAsync(
        AssessmentReportSnapshot snapshot, CaseReportArtifactKind kind, System.Diagnostics.Activity? timing,
        CancellationToken cancellationToken)
    {
        // The fee note and the Principal's own invoice print no photo and no signature.
        if (kind is CaseReportArtifactKind.FeeNote or CaseReportArtifactKind.PrincipalInvoice)
        {
            timing?.SetTag("photo.count", 0);
            return new(null, [], [], ReportResources.Logo());
        }
        if (kind == CaseReportArtifactKind.AssessmentReport && !snapshot.IncludeVehicleImages)
        {
            timing?.SetTag("photo.count", 0);
            return new(null, [], SignatureFor(snapshot.Signatory), ReportResources.Logo());
        }
        var ordered = snapshot.OrderedPhotos;
        timing?.SetTag("photo.count", ordered.Count);
        var lead = kind == CaseReportArtifactKind.AssessmentReport
            ? ordered.FirstOrDefault(photo => photo.Role == CaseAssetReportRole.Overview)
            : null;
        byte[]? leadImage = null;
        var photos = new PreparedReportPhoto[ordered.Count];
        var made = new ConcurrentQueue<MadePicture>();
        // Each photo lands in its own place, so the order the Engineer gave is
        // the order printed whatever order the photos finish in. The loop's
        // token is the gate's, linked: a photo that fails cancels the others
        // in flight and no further photo is opened. A render that is abandoned
        // keeps its gate slot until both photos in flight have stopped.
        await Parallel.ForEachAsync(
            Enumerable.Range(0, ordered.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = ImagesPreparedAtOnce,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var photo = ordered[index];
                var leads = ReferenceEquals(photo, lead);
                var slot = leads
                    ? await ReadKeptAsync(photo, ReportChrome.LeadSlotHeight, token).ConfigureAwait(false)
                    : null;
                var page = await ReadKeptAsync(photo, null, token).ConfigureAwait(false);
                if (page is null || (leads && slot is null))
                {
                    var content = await photo.OpenAsync(token).ConfigureAwait(false);
                    if (leads)
                    {
                        slot ??= Prepare(content, photo, ReportChrome.LeadSlotHeight, made, token);
                    }
                    page ??= Prepare(content, photo, null, made, token);
                }
                else
                {
                    // Served from the cache without its source being read:
                    // a cache hit, and among them a kept-picture hit.
                    DocumentReadTelemetry.RecordPhotoCache(hit: true);
                    DocumentReadTelemetry.RecordPhotoKept();
                }
                if (leads)
                {
                    leadImage = slot;
                }
                photos[index] = new PreparedReportPhoto(page, photo.FullPage);
            }).ConfigureAwait(false);
        // Not awaited: the render has its pictures, and only a later one reads
        // these. One writer at a time in the process, so no more than one
        // report's pictures are ever held beyond the render in progress; a
        // render that finds it busy keeps nothing.
        if (!made.IsEmpty && Interlocked.CompareExchange(ref keeping, 1, 0) == 0)
        {
            _ = KeepAsync([.. made]);
        }
        return new(leadImage, photos, SignatureFor(snapshot.Signatory), ReportResources.Logo());
    }

    private sealed record MadePicture(VersionDerivedCopies Copies, string Variant, byte[] Content);

    /// <summary>
    /// The kept picture, or <c>null</c> to make it from the image: a copy that
    /// cannot be read, whatever the reason, never fails a report.
    /// </summary>
    private async Task<byte[]?> ReadKeptAsync(
        ReportImageEvidence photo, float? slotHeight, CancellationToken cancellationToken)
    {
        if (photo.Content.DerivedCopies is not { } copies)
        {
            return null;
        }
        try
        {
            return await copies.ReadAsync(
                ReportPhotoPreparation.KeptVariant(photo.Sha256, photo.Rotation, photo.AppliedCrop, slotHeight),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger is not null)
            {
                LogPictureNotRead(logger, exception);
            }
            return null;
        }
    }

    private static byte[] Prepare(
        byte[] content,
        ReportImageEvidence photo,
        float? slotHeight,
        ConcurrentQueue<MadePicture> made,
        CancellationToken cancellationToken)
    {
        var picture = ReportPhotoPreparation.Prepare(
            content, photo.CustodyReference, photo.Rotation, photo.AppliedCrop, slotHeight, cancellationToken);
        if (photo.Content.DerivedCopies is { } copies)
        {
            made.Enqueue(new(
                copies,
                ReportPhotoPreparation.KeptVariant(photo.Sha256, photo.Rotation, photo.AppliedCrop, slotHeight),
                picture));
        }
        return picture;
    }

    /// <summary>
    /// Keeps the pictures one render made, one at a time, so that a large
    /// report never writes many at once. Best effort: after one failure the
    /// rest are left, and the next render prepares whatever is not there.
    /// </summary>
    private async Task KeepAsync(IReadOnlyList<MadePicture> made)
    {
        try
        {
            foreach (var picture in made)
            {
                using var bounded = new CancellationTokenSource(CachedDocumentContentStore.FilingPublishTimeout);
                await picture.Copies.KeepAsync(picture.Variant, picture.Content, bounded.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            if (logger is not null)
            {
                LogPictureNotKept(logger, exception);
            }
        }
        finally
        {
            Interlocked.Exchange(ref keeping, 0);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A kept print picture could not be read from the content cache, so it is prepared again.")]
    private static partial void LogPictureNotRead(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A report's print pictures could not all be kept in the content cache, so the next render prepares the rest again.")]
    private static partial void LogPictureNotKept(ILogger logger, Exception exception);

    private RenderedReportArtifact Artifact(string fileName, byte[] pdf, int pageCount) =>
        new(
            fileName,
            pdf,
            pageCount,
            Convert.ToHexStringLower(SHA256.HashData(pdf)),
            AssessmentReportContract.TemplateVersion,
            EngineVersion);

    private byte[] SignatureFor(ReportSignatory signatory) =>
        GetOrPrepareSignature(signatory.SignatureContent, PrepareSignature);

    /// <summary>
    /// The prepared signature PNG, kept by the SHA-256 of the stored signature
    /// it was prepared from, so a signatory's signature is decoded and
    /// re-encoded once rather than for every artifact rendered. A changed
    /// signature has a new hash and so a new entry; the oldest entry goes when
    /// <see cref="SignatureCapacity"/> are kept. A preparation that fails is
    /// never kept: the next render prepares it again and fails the same way.
    /// The preparation runs outside the lock; two renders that miss together
    /// both prepare it and the first result stays.
    /// </summary>
    internal byte[] GetOrPrepareSignature(byte[] stored, Func<byte[], byte[]> prepare)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(prepare);
        var key = new SignatureKey(Convert.ToHexStringLower(SHA256.HashData(stored)));
        if (cache.TryGetValue(key, out byte[]? kept) && kept is not null)
        {
            return kept;
        }

        var fresh = prepare(stored);
        lock (signatureGate)
        {
            if (cache.TryGetValue(key, out byte[]? raced) && raced is not null)
            {
                return raced;
            }

            if (keptSignatures.Count >= SignatureCapacity)
            {
                cache.Remove(keptSignatures.Dequeue());
            }

            cache.Set(key, fresh);
            keptSignatures.Enqueue(key);
            return fresh;
        }
    }

    /// <summary>
    /// The signature as the page prints it, prepared once per stored signature
    /// (<see cref="GetOrPrepareSignature"/>): decoded once, EXIF orientation
    /// applied, re-encoded losslessly so any accepted source format prints
    /// the same way and undecodable bytes fail closed.
    /// </summary>
    private static byte[] PrepareSignature(byte[] stored)
    {
        using var data = SKData.CreateCopy(stored);
        using var codec = SKCodec.Create(data)
            ?? throw new ReportRenderRejectedException("The report signature image could not be decoded.");
        using var decoded = SKBitmap.Decode(codec)
            ?? throw new ReportRenderRejectedException("The report signature image could not be decoded.");
        var origin = codec.EncodedOrigin;
        var transposed = EncodedImageOrientation.IsTransposed(origin);
        var width = transposed ? decoded.Height : decoded.Width;
        var height = transposed ? decoded.Width : decoded.Height;
        using var shown = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(shown))
        {
            canvas.Clear(SKColors.Transparent);
            EncodedImageOrientation.Apply(canvas, origin, width, height);
            canvas.DrawBitmap(decoded, 0, 0);
        }
        using var image = SKImage.FromBitmap(shown);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new ReportRenderRejectedException("The report signature image could not be prepared for print.");
        return encoded.ToArray();
    }

}
