using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Tests.Reports;

public sealed class PrepareReportPrintPicturesTests
{
    [Fact]
    public async Task FailureDefersTheVersionAndTheRunContinues()
    {
        var failed = Guid.NewGuid();
        var other = Guid.NewGuid();
        var candidates = new Candidates([Candidate(failed, false), Candidate(failed, true), Candidate(other, false)]);
        var keeper = new Keeper(failed);
        var result = await new PrepareReportPrintPictures(candidates, keeper).ExecuteAsync(3);
        Assert.Equal(3, result.Candidates);
        Assert.Equal(1, result.Failures);
        Assert.Equal(1, result.Prepared);
        Assert.Equal(failed, Assert.Single(candidates.Deferred));
        Assert.Equal(2, keeper.Calls);
    }

    [Fact]
    public async Task CancellationEndsTheRun()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var candidates = new Candidates([Candidate(Guid.NewGuid(), false)]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PrepareReportPrintPictures(candidates, new Keeper(Guid.Empty)).ExecuteAsync(1, source.Token));
    }

    private static ReportPrintPictureCandidate Candidate(Guid versionId, bool slot) =>
        new(Guid.NewGuid(), Guid.NewGuid(), versionId, "sha", 1, "image/jpeg", CaseAssetRotation.None, CaseAssetCrop.Full, slot);

    private sealed class Candidates(IReadOnlyList<ReportPrintPictureCandidate> items) : IListReportPrintPictureCandidates
    {
        public List<Guid> Deferred { get; } = [];
        public Task<IReadOnlyList<ReportPrintPictureCandidate>> ListAsync(int maximumItems, CancellationToken cancellationToken) => Task.FromResult(items);
        public void Defer(Guid versionId) => Deferred.Add(versionId);
    }

    private sealed class Keeper(Guid failure) : IKeepReportPrintPicture
    {
        public int Calls { get; private set; }
        public Task<ReportPrintPictureOutcome> KeepAsync(ActionActor actor, ReportPrintPictureCandidate candidate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            if (candidate.VersionId == failure) throw new IOException("test");
            return Task.FromResult(ReportPrintPictureOutcome.Made);
        }
    }
}
