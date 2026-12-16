using Pegasus.Core.Documents;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Documents;

/// <summary>
/// The background sweep makes one Word document's PDF rendering each run as
/// the system worker. Box still making it is an expected wait: it is tried
/// once more next run and then set aside, and no outcome of a Word document
/// touches the image thumbnails.
/// </summary>
public sealed class PrepareWordPreviewsTests
{
    [Fact]
    public async Task ACandidateIsRenderedAsTheSystemWorkerThroughTheViewersOwnPreview()
    {
        var candidate = Candidate(isRetry: false);
        var renderer = new Renderer(RenderOutcome.Made);

        var result = await new PrepareWordPreviews(new Candidates(candidate), renderer).ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(1, 1, 0, 0, 0, null), result);
        var request = Assert.Single(renderer.Requests);
        Assert.Equal(ActorKind.SystemWorker, request.Actor.Kind);
        Assert.Equal(candidate.CaseId, request.Preview.CaseId);
        Assert.Equal(candidate.OccurrenceId, request.Preview.OccurrenceId);
        Assert.Equal(candidate.DocumentId, request.Preview.DocumentId);
        Assert.Equal(candidate.VersionId, request.Preview.VersionId);
        Assert.Equal(candidate.FileName, request.Preview.FileName);
        Assert.Equal(candidate.Sha256, request.Preview.Sha256);
        Assert.Equal(candidate.ContentLength, request.Preview.ContentLength);
        Assert.Equal(DocumentCustodyStatus.Confirmed, request.Preview.CustodyStatus);
    }

    [Fact]
    public async Task NoCandidateRendersNothing()
    {
        var renderer = new Renderer(RenderOutcome.Made);

        var result = await new PrepareWordPreviews(new Candidates(null), renderer).ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(0, 0, 0, 0, 0, null), result);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task BoxStillMakingItIsTriedOnceMoreThenSetAside()
    {
        var first = Candidate(isRetry: false);
        var listed = new Candidates(first);
        var sweep = new PrepareWordPreviews(listed, new Renderer(RenderOutcome.Pending));

        var firstResult = await sweep.ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(1, 0, 1, 0, 0, null), firstResult);
        Assert.Equal(first.VersionId, Assert.Single(listed.Retried));
        Assert.Empty(listed.Deferred);

        listed.Next = first with { IsRetry = true };
        var secondResult = await sweep.ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(1, 0, 1, 0, 0, null), secondResult);
        Assert.Equal(first.VersionId, Assert.Single(listed.Retried));
        Assert.Equal(first.VersionId, Assert.Single(listed.Deferred));
    }

    [Fact]
    public async Task ARenderingBoxCannotMakeIsSetAsideAndCounted()
    {
        var candidate = Candidate(isRetry: false);
        var listed = new Candidates(candidate);

        var result = await new PrepareWordPreviews(listed, new Renderer(RenderOutcome.None)).ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(1, 0, 0, 1, 0, null), result);
        Assert.Equal(candidate.VersionId, Assert.Single(listed.Deferred));
        Assert.Empty(listed.Retried);
    }

    [Theory]
    [InlineData("io", RenderOutcome.Failed, nameof(IOException))]
    [InlineData("timed-out", RenderOutcome.TimedOut, nameof(TaskCanceledException))]
    public async Task AFailureIsThatVersionsAndItIsSetAside(string row, RenderOutcome outcome, string name)
    {
        _ = row;
        var candidate = Candidate(isRetry: false);
        var listed = new Candidates(candidate);

        var result = await new PrepareWordPreviews(listed, new Renderer(outcome)).ExecuteAsync();

        Assert.Equal(new PrepareWordPreviewsResult(1, 0, 0, 0, 1, name), result);
        Assert.Equal(candidate.VersionId, Assert.Single(listed.Deferred));
        Assert.Empty(listed.Retried);
    }

    [Fact]
    public async Task ACancelledHostStopsTheSweep()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var sweep = new PrepareWordPreviews(
            new Candidates(Candidate(isRetry: false)), new Renderer(RenderOutcome.Made, honourCancellation: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sweep.ExecuteAsync(cancellation.Token));
    }

    /// <summary>
    /// A Box that holds a retried version past the run's budget gives that
    /// version up: it is set aside and no longer first, so the next run
    /// reaches the next file; the cancellation itself still ends the run.
    /// </summary>
    [Fact]
    public async Task ABudgetEndedAttemptSetsItsVersionAsideAndStillEndsTheRun()
    {
        var held = Candidate(isRetry: true);
        var listed = new Candidates(held);
        using var budget = new CancellationTokenSource();
        await budget.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PrepareWordPreviews(listed, new Renderer(RenderOutcome.Made, honourCancellation: true))
                .ExecuteAsync(budget.Token));

        Assert.Equal(held.VersionId, Assert.Single(listed.Deferred));
        Assert.Empty(listed.Retried);

        // The next run, with a live token, takes the next file.
        var next = Candidate(isRetry: false);
        listed.Next = next;
        var renderer = new Renderer(RenderOutcome.Made);
        Assert.Equal(
            new PrepareWordPreviewsResult(1, 1, 0, 0, 0, null),
            await new PrepareWordPreviews(listed, renderer).ExecuteAsync());
        Assert.Equal(next.VersionId, Assert.Single(renderer.Requests).Preview.VersionId);
    }

    private static DocumentWordCandidate Candidate(bool isRetry) =>
        new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Letter.docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            new string('b', 64),
            2048,
            isRetry);

    public enum RenderOutcome
    {
        Made,
        None,
        Pending,
        Failed,
        TimedOut
    }

    private sealed class Candidates(DocumentWordCandidate? next)
        : IListDocumentThumbnailCandidates
    {
        public DocumentWordCandidate? Next { get; set; } = next;

        public List<Guid> Retried { get; } = [];

        public List<Guid> Deferred { get; } = [];

        public Task<IReadOnlyList<DocumentThumbnailCandidate>> ListAsync(
            int maximumItems,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DocumentThumbnailCandidate>>([]);

        public Task<DocumentWordCandidate?> ListWordAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Next);

        public void RetryWord(Guid versionId) => Retried.Add(versionId);

        public void Defer(Guid versionId) => Deferred.Add(versionId);
    }

    private sealed class Renderer(RenderOutcome outcome, bool honourCancellation = false) : IRenderDocumentAsPdf
    {
        public List<(ActionActor Actor, CaseDocumentPreview Preview)> Requests { get; } = [];

        public Task<byte[]?> RenderAsync(
            ActionActor actor,
            CaseDocumentPreview preview,
            CancellationToken cancellationToken)
        {
            Requests.Add((actor, preview));
            if (honourCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return outcome switch
            {
                RenderOutcome.Pending => throw new PdfRenderingPendingException(),
                RenderOutcome.Failed => throw new IOException("Box said later."),
                RenderOutcome.TimedOut => throw new TaskCanceledException("The read timed out."),
                RenderOutcome.None => Task.FromResult<byte[]?>(null),
                _ => Task.FromResult<byte[]?>([1, 2, 3])
            };
        }

        public Task<byte[]?> RenderIntakeAssetAsync(
            ActionActor actor,
            IntakeAssetPreview asset,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
