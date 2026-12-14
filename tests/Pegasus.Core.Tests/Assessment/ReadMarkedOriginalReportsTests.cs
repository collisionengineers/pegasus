using System.Security.Cryptography;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Assessment;

public sealed class ReadMarkedOriginalReportsTests
{
    private static readonly byte[] Bytes = "%PDF marked report"u8.ToArray();
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Bytes));

    [Theory]
    [InlineData(OriginalReportReadState.Read, 1, 0, false)]
    [InlineData(OriginalReportReadState.NotRecognised, 0, 1, false)]
    [InlineData(OriginalReportReadState.AwaitingOcr, 0, 1, true)]
    [InlineData(OriginalReportReadState.Unreadable, 0, 1, false)]
    public async Task EachEndingIsRecordedOnce(OriginalReportReadState state, int read, int notRead, bool deferred)
    {
        var report = Report();
        var store = new Store(report);
        var reading = new OriginalReportRead(state);

        var result = await Sweep(store, new Reader(reading)).ExecuteAsync(10);

        Assert.Equal(new ReadMarkedOriginalReportsResult(1, read, notRead, 0, null), result);
        Assert.Equal((report, reading), Assert.Single(store.Recorded));
        Assert.Equal(deferred, store.Deferred.Contains(report.VersionId));
        var request = Assert.Single(store.Requests);
        Assert.Equal(ActorKind.SystemWorker, request.Actor.Kind);
        Assert.Equal(report.CaseId, request.CaseId);
    }

    [Fact]
    public async Task AReadingThatFailedForNowRecordsNothingAndWaits()
    {
        var failed = Report();
        var unavailable = Report();
        var wrongBytes = Report() with { Sha256 = new string('0', 64) };
        var store = new Store(failed, unavailable, wrongBytes) { Unavailable = unavailable.VersionId };

        var result = await Sweep(store, new Reader(OriginalReportRead.FailedForNow)).ExecuteAsync(10);

        Assert.Equal(new ReadMarkedOriginalReportsResult(3, 0, 0, 3, nameof(IOException)), result);
        Assert.Empty(store.Recorded);
        Assert.Equal([failed.VersionId, unavailable.VersionId, wrongBytes.VersionId], store.Deferred);
    }

    [Fact]
    public async Task AFileTooLargeToReadIsRecordedWithoutBeingOpened()
    {
        var store = new Store(Report() with { ContentLength = ReadOriginalReport.MaximumDocumentBytes + 1L });
        var reader = new Reader(new(OriginalReportReadState.Read));

        var result = await Sweep(store, reader).ExecuteAsync(10);

        Assert.Equal(new ReadMarkedOriginalReportsResult(1, 0, 1, 0, null), result);
        Assert.Equal(OriginalReportReadState.Unreadable, Assert.Single(store.Recorded).Read.State);
        Assert.Empty(store.Requests);
        Assert.Equal(0, reader.Reads);
    }

    [Fact]
    public async Task AReportUnmarkedWhileItWasReadIsNotCounted()
    {
        var store = new Store(Report()) { Refuses = true };

        var result = await Sweep(store, new Reader(new(OriginalReportReadState.Read))).ExecuteAsync(10);

        Assert.Equal(new ReadMarkedOriginalReportsResult(1, 0, 0, 0, null), result);
        Assert.Empty(store.Deferred);
    }

    /// <summary>
    /// The time budget ends the run during a report that reads slowly. That
    /// report waits, so the next run reaches the older one behind it.
    /// </summary>
    [Fact]
    public async Task AReportTheRunEndedDuringWaitsSoTheNextRunReadsTheOlderOne()
    {
        var slow = Report();
        var older = Report();
        var store = new Store(slow, older);
        using var budget = new CancellationTokenSource();
        var reader = new Reader(new(OriginalReportReadState.Read)) { EndsTheRun = budget };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Sweep(store, reader).ExecuteAsync(10, budget.Token));

        Assert.Equal([slow.VersionId], store.Deferred);
        Assert.Empty(store.Recorded);

        reader.EndsTheRun = null;
        await Sweep(store, reader).ExecuteAsync(10);

        Assert.Equal(older, Assert.Single(store.Recorded).Report);
    }

    private static ReadMarkedOriginalReports Sweep(Store store, Reader reader) => new(store, store, reader);

    private static UnreadOriginalReport Report() => new(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "report.pdf", "application/pdf", Bytes.Length, Hash);

    private sealed class Store(params UnreadOriginalReport[] listed) : IUnreadOriginalReports, IReadLogicalDocumentVersion
    {
        public Guid? Unavailable { get; init; }

        public bool Refuses { get; init; }

        public List<(UnreadOriginalReport Report, OriginalReportRead Read)> Recorded { get; } = [];

        public List<Guid> Deferred { get; } = [];

        public List<ReadLogicalDocumentVersionRequest> Requests { get; } = [];

        public Task<IReadOnlyList<UnreadOriginalReport>> ListAsync(int maximumItems, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UnreadOriginalReport>>(
                [.. listed.Where(report => !Deferred.Contains(report.VersionId))]);

        public Task<bool> RecordAsync(
            UnreadOriginalReport report, OriginalReportRead read, CancellationToken cancellationToken)
        {
            if (!Refuses)
            {
                Recorded.Add((report, read));
            }

            return Task.FromResult(!Refuses);
        }

        public void Defer(Guid versionId) => Deferred.Add(versionId);

        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return request.VersionId == Unavailable
                ? throw new IOException("The file is unavailable.")
                : Task.FromResult(new LogicalDocumentContent(
                    new MemoryStream(Bytes), request.DocumentId, request.VersionId, null, request.ExpectedSha256,
                    Bytes.Length, "report.pdf", "application/pdf"));
        }
    }

    private sealed class Reader(OriginalReportRead read) : IReadOriginalReport
    {
        public int Reads { get; private set; }

        /// <summary>The run's time budget, used up by the read; null when a read is quick.</summary>
        public CancellationTokenSource? EndsTheRun { get; set; }

        public Task<OriginalReportRead> ForContentAsync(
            string fileName, string mediaType, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            Reads++;
            EndsTheRun?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(read);
        }

        public Task<OriginalReportRead> ForDocumentAsync(
            ActionActor actor, Guid caseId, Guid occurrenceId, Guid versionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportReading?> ForIntakeAsync(
            Guid receiptId, Guid standaloneAuditEvidenceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OriginalReportRecognition> RecogniseFiledAssetAsync(
            Guid receiptId, IntakeAssetRecord asset, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
