using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Support;

namespace Pegasus.Core.Documents;

/// <summary>
/// One confirmed, current image version whose gallery thumbnail has not been
/// made: the identity a thumbnail read needs. The plain gallery rendering
/// carries no rotation and no crop; a photograph's saved rotation and crop is
/// a candidate of its own, named by the same two values a tile asks with.
/// </summary>
public sealed record DocumentThumbnailCandidate(
    Guid CaseId,
    Guid DocumentId,
    Guid VersionId,
    string Sha256,
    long ContentLength,
    string MediaType,
    CaseAssetRotation Rotation = CaseAssetRotation.None,
    CaseAssetCrop? Crop = null);

/// <summary>
/// One confirmed, current Word version whose PDF rendering has not been made,
/// with the occurrence a viewer would open it by. <paramref name="IsRetry"/> is
/// set when an earlier run found Box still making the rendering and this is
/// the one further attempt.
/// </summary>
public sealed record DocumentWordCandidate(
    Guid CaseId,
    Guid OccurrenceId,
    Guid DocumentId,
    Guid VersionId,
    string FileName,
    string MediaType,
    string Sha256,
    long ContentLength,
    bool IsRetry);

/// <summary>
/// The versions the background sweep should make thumbnails for.
/// </summary>
public interface IListDocumentThumbnailCandidates
{
    /// <summary>
    /// Confirmed, current, thumbnailable versions with no live plain
    /// thumbnail, then the saved rotation and crop of a photograph that has
    /// no live thumbnail of that variant, at most
    /// <paramref name="maximumItems"/> in all.
    /// </summary>
    Task<IReadOnlyList<DocumentThumbnailCandidate>> ListAsync(
        int maximumItems,
        CancellationToken cancellationToken);

    /// <summary>
    /// The one Word version the sweep makes a PDF rendering for next: one
    /// that Box was still making the rendering of at the last attempt first,
    /// while it is still eligible, otherwise the newest confirmed, current,
    /// unremoved Word version with no live rendering. None when there is
    /// none.
    /// </summary>
    Task<DocumentWordCandidate?> ListWordAsync(CancellationToken cancellationToken);

    /// <summary>
    /// A Word version Box was still making the rendering of: it is listed
    /// first next run, once, while it is still eligible.
    /// </summary>
    void RetryWord(Guid versionId);

    /// <summary>
    /// A version whose thumbnail or rendering could not be made this time. It
    /// is not listed again for a while, so it cannot take a place in every
    /// run ahead of newer photographs.
    /// </summary>
    void Defer(Guid versionId);
}

public sealed record PrepareDocumentThumbnailsResult(
    int Candidates,
    int Prepared,
    int Unrenderable,
    int Failures,
    string? FirstFailure);

/// <summary>
/// Makes the plain gallery thumbnails of newly filed photographs, and the
/// thumbnails of their saved rotation and crop, before anyone opens the
/// gallery, so the first view reads a small cached rendering
/// instead of waiting for Box and the renderer.
/// </summary>
/// <remarks>
/// It runs as the system worker, one version at a time, through the same
/// <see cref="IReadCaseDocumentThumbnail"/> a gallery tile uses: the same
/// authorisation, custody-hash verification and cache. Nothing a user sees
/// changes; a version that could not be done here is made on its first view,
/// exactly as before.
/// </remarks>
public sealed class PrepareDocumentThumbnails(
    IListDocumentThumbnailCandidates candidates,
    IReadCaseDocumentThumbnail thumbnails)
{
    public const string ActorId = "document-thumbnails";

    private readonly IListDocumentThumbnailCandidates candidates =
        candidates ?? throw new ArgumentNullException(nameof(candidates));
    private readonly IReadCaseDocumentThumbnail thumbnails =
        thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));

    public async Task<PrepareDocumentThumbnailsResult> ExecuteAsync(
        int maximumItems,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var actor = ActionActor.SystemWorker(ActorId);
        var listed = await candidates.ListAsync(maximumItems, cancellationToken);
        var prepared = 0;
        var unrenderable = 0;
        var failures = 0;
        string? firstFailure = null;
        HashSet<Guid> deferredInRun = [];
        foreach (var candidate in listed)
        {
            // A version already deferred in this run is not opened again for
            // its other variant: the source and the decode would be the same.
            if (deferredInRun.Contains(candidate.VersionId))
            {
                continue;
            }
            if (!CaseDocumentThumbnails.IsThumbnailable(candidate.MediaType))
            {
                unrenderable++;
                Defer(candidate.VersionId);
                continue;
            }
            try
            {
                await using var thumbnail = await thumbnails.OpenAsync(
                    new CaseDocumentThumbnailRequest(
                        actor,
                        candidate.CaseId,
                        candidate.DocumentId,
                        candidate.VersionId,
                        candidate.Sha256,
                        candidate.ContentLength,
                        candidate.MediaType,
                        candidate.Rotation,
                        candidate.Crop),
                    cancellationToken);
                if (thumbnail is null)
                {
                    unrenderable++;
                    Defer(candidate.VersionId);
                }
                else
                {
                    prepared++;
                }
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception)
                || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // One version's failure is that version's, a timed-out read
                // included: its first view makes the thumbnail instead, and
                // the sweep carries on.
                failures++;
                firstFailure ??= ExceptionLogText.TypeOrSql(exception);
                Defer(candidate.VersionId);
            }
        }
        return new(listed.Count, prepared, unrenderable, failures, firstFailure);

        void Defer(Guid versionId)
        {
            deferredInRun.Add(versionId);
            candidates.Defer(versionId);
        }
    }
}

public sealed record PrepareWordPreviewsResult(
    int Candidates,
    int Prepared,
    int Pending,
    int Unrenderable,
    int Failures,
    string? FirstFailure);

/// <summary>
/// Makes the PDF rendering of one newly filed Word document each run, before
/// anyone previews it, so the first view finds it kept instead of waiting for
/// Box (operator, 11 December 2026: the rendering is prepared in the
/// background when a Word file is filed).
/// </summary>
/// <remarks>
/// It runs as the system worker through the same <see cref="IRenderDocumentAsPdf"/>
/// a viewer uses: the same authorisation, custody-hash verification and cache.
/// The first request for a rendering also starts Box making it, so a run that
/// finds Box still at it tries the same version once more the next minute and
/// then sets it aside for a day; it is then made on its first view, exactly as
/// before. Nothing a user sees changes.
/// </remarks>
public sealed class PrepareWordPreviews(
    IListDocumentThumbnailCandidates candidates,
    IRenderDocumentAsPdf renderer)
{
    private readonly IListDocumentThumbnailCandidates candidates =
        candidates ?? throw new ArgumentNullException(nameof(candidates));
    private readonly IRenderDocumentAsPdf renderer =
        renderer ?? throw new ArgumentNullException(nameof(renderer));

    public async Task<PrepareWordPreviewsResult> ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var candidate = await candidates.ListWordAsync(cancellationToken);
        if (candidate is null)
        {
            return new(0, 0, 0, 0, 0, null);
        }
        try
        {
            var rendering = await renderer.RenderAsync(
                ActionActor.SystemWorker(PrepareDocumentThumbnails.ActorId),
                new CaseDocumentPreview(
                    candidate.CaseId,
                    candidate.OccurrenceId,
                    candidate.DocumentId,
                    candidate.VersionId,
                    candidate.FileName,
                    candidate.MediaType,
                    candidate.ContentLength,
                    candidate.Sha256,
                    DocumentCustodyStatus.Confirmed),
                cancellationToken);
            if (rendering is null)
            {
                candidates.Defer(candidate.VersionId);
                return new(1, 0, 0, 1, 0, null);
            }
            return new(1, 1, 0, 0, 0, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The run's budget ended, or the host is stopping. The version
            // gives up its place either way, so a Box that holds it past the
            // budget cannot keep the one Word slot every minute; the host
            // stopping is the caller's to see, so the exception goes on.
            candidates.Defer(candidate.VersionId);
            throw;
        }
        catch (PdfRenderingPendingException)
        {
            // Box is still making it, which is an expected wait and not a
            // fault: one more attempt next minute, then a day's rest.
            if (candidate.IsRetry)
            {
                candidates.Defer(candidate.VersionId);
            }
            else
            {
                candidates.RetryWord(candidate.VersionId);
            }
            return new(1, 0, 1, 0, 0, null);
        }
        catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception)
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // This version's failure, a timed-out read included: its first
            // view makes the rendering instead.
            candidates.Defer(candidate.VersionId);
            return new(1, 0, 0, 0, 1, ExceptionLogText.TypeOrSql(exception));
        }
    }
}
