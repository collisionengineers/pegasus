using System.Security.Cryptography;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardPhotoReaderTests
{
    private static readonly byte[] Image = [1, 2, 3];

    [Fact]
    public async Task OffDoesNotReadOrRecordTheImage()
    {
        var store = new FakeReadings();
        var engine = new FakeEngine();
        var reader = new DashboardPhotoReader(new(false), engine, store, new FakeLabels(), new FakeArtifacts());
        await reader.ReadAsync(Receipt(), Asset(), CancellationToken.None);
        Assert.Null(store.Reading);
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task EnabledStoresTheLineAndReusesAnExistingAssetResult()
    {
        var store = new FakeReadings();
        var engine = new FakeEngine();
        var reader = new DashboardPhotoReader(new(true), engine, store, new FakeLabels(), new FakeArtifacts());
        var receipt = Receipt();
        var asset = Asset();
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        Assert.Equal(1, engine.Calls);
        Assert.NotNull(store.Reading);
        Assert.Equal(35511, store.Reading.Figure);
        Assert.True(store.Reading.LabelledDashboard);
        Assert.Equal(DashboardMileageUnit.Miles, store.Reading.Unit);
    }

    [Fact]
    public async Task APreviouslyReadPhotoIsOfferedAgainAfterTheReceiptIsAssociated()
    {
        var store = new FakeReadings();
        var engine = new FakeEngine();
        var sink = new FakeSink();
        var reader = new DashboardPhotoReader(new(true), engine, store, new FakeLabels(), new FakeArtifacts(), sink);
        var receipt = Receipt();
        var asset = Asset();
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        await reader.ReadAsync(receipt with { AcceptedCaseId = Guid.NewGuid() }, asset, CancellationToken.None);
        Assert.Equal(1, engine.Calls);
        Assert.Equal(2, sink.Readings.Count);
        Assert.Equal(asset.Id, sink.Readings[1].IntakeAssetId);
        Assert.True(sink.Readings[1].LabelledDashboard);
    }

    [Fact]
    public async Task AnUnlabelledPhotoIsReadAndOfferedWithItsLabelState()
    {
        var sink = new FakeSink();
        var reader = new DashboardPhotoReader(new(true), new FakeEngine(), new FakeReadings(),
            new FakeLabels(false), new FakeArtifacts(), sink);
        await reader.ReadAsync(Receipt(), Asset(), CancellationToken.None);
        var reading = Assert.Single(sink.Readings);
        Assert.False(reading.LabelledDashboard);
        Assert.Equal(35511, reading.Figure);
    }

    [Fact]
    public async Task ATransientArtifactFailureIsNotStoredAndTheNextAttemptReadsTheImage()
    {
        var store = new FakeReadings();
        var artifacts = new FailOnceArtifacts();
        var reader = new DashboardPhotoReader(new(true), new FakeEngine(), store, new FakeLabels(), artifacts);
        var receipt = Receipt(); var asset = Asset();
        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(receipt, asset, CancellationToken.None));
        Assert.Null(store.Reading);
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        Assert.Equal(35511, store.Reading?.Figure);
    }

    [Fact]
    public async Task MissingArtifactIsRecordedImmediatelyWithoutCallingTheEngine()
    {
        var store = new FakeReadings();
        var engine = new FakeEngine();
        var reader = new DashboardPhotoReader(new(true), engine, store, new FakeLabels(), new MissingArtifacts());
        await reader.ReadAsync(Receipt(), Asset(), CancellationToken.None);
        Assert.Equal(DashboardDeclineReason.ArtifactMissing, store.Reading?.DeclineReason);
        Assert.Equal(0, engine.Calls);
    }

    [Fact]
    public async Task ATransientModelFailureIsNotStoredAndTheNextAttemptIsRetried()
    {
        var store = new FakeReadings(); var engine = new FailOnceEngine();
        var reader = new DashboardPhotoReader(new(true), engine, store, new FakeLabels(), new FakeArtifacts());
        var receipt = Receipt(); var asset = Asset();
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(receipt, asset, CancellationToken.None));
        Assert.Null(store.Reading);
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        Assert.Equal(2, engine.Calls);
        Assert.Equal(35511, store.Reading?.Figure);
    }

    [Theory]
    [InlineData(DashboardDeclineReason.ImageDimensionsExcessive)]
    [InlineData(DashboardDeclineReason.RecognitionFailure)]
    [InlineData(DashboardDeclineReason.TimedOut)]
    public async Task APerPictureFailureIsRecordedOnce(DashboardDeclineReason reason)
    {
        var store = new FakeReadings(); var engine = new DecliningEngine(reason);
        var reader = new DashboardPhotoReader(new(true), engine, store, new FakeLabels(), new FakeArtifacts());
        var receipt = Receipt(); var asset = Asset();
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        await reader.ReadAsync(receipt, asset, CancellationToken.None);
        Assert.Equal(reason, store.Reading?.DeclineReason);
        Assert.Equal(1, engine.Calls);
    }

    [Fact]
    public async Task OutOfMemoryIsRecordedForThisPicture()
    {
        var store = new FakeReadings();
        var reader = new DashboardPhotoReader(new(true), new OutOfMemoryEngine(), store, new FakeLabels(), new FakeArtifacts());
        await reader.ReadAsync(Receipt(), Asset(), CancellationToken.None);
        Assert.Equal(DashboardDeclineReason.RecognitionFailure, store.Reading?.DeclineReason);
    }

    private static IntakeAssetRecord Asset() => new(
        Guid.NewGuid(), "attachment", "dashboard.jpg", "image/jpeg", IntakeAssetKind.Attachment,
        IntakeAssetDisposition.Attachment, Image.Length, Convert.ToHexString(SHA256.HashData(Image)),
        "key", null, null, 300, 300);

    private static IntakeReceipt Receipt() => new(
        Guid.NewGuid(), "image.jpg", "image/jpeg", Image.Length, Convert.ToHexString(SHA256.HashData(Image)),
        new(IntakeSourceChannel.ManualUpload, "test"), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
        IntakeDecision.NeedsSorting, "test", [], [], null, [], null, null, false, "test", "1", null, null);

    private sealed class FakeEngine : IDashboardOcrEngine
    {
        public int Calls { get; private set; }
        public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            Calls++;
            return [new(": 35511 mi", 0.821, new(0, 0, 100, 20))];
        }
    }

    private sealed class FailOnceEngine : IDashboardOcrEngine
    {
        public int Calls { get; private set; }
        public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            if (++Calls == 1) throw new InvalidOperationException();
            return [new(": 35511 mi", 0.821, new(0, 0, 100, 20))];
        }
    }

    private sealed class DecliningEngine(DashboardDeclineReason reason) : IDashboardOcrEngine
    {
        public int Calls { get; private set; }
        public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            Calls++;
            throw new DashboardImageException(reason);
        }
    }

    private sealed class OutOfMemoryEngine : IDashboardOcrEngine
    {
        public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken) =>
            throw new InsufficientMemoryException();
    }

    private sealed class FakeLabels(bool labelled = true) : IDashboardPhotoLabelLookup
    {
        public Task<bool> IsDashboardCaptureAsync(IntakeReceipt receipt, Guid assetId, CancellationToken cancellationToken) => Task.FromResult(labelled);
        public Task<string?> FindPrincipalCodeAsync(IntakeReceipt receipt, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    }

    private sealed class FakeReadings : IDashboardMileageReadingStore
    {
        public DashboardMileageReading? Reading { get; private set; }
        public Task<DashboardMileageReading> RecordAsync(DashboardMileageReading reading, CancellationToken cancellationToken)
        {
            Reading = reading;
            return Task.FromResult(reading);
        }
        public Task<DashboardMileageReading?> FindByAssetAsync(Guid intakeAssetId, CancellationToken cancellationToken) => Task.FromResult(Reading);
    }

    private sealed class FakeSink : IDashboardMileageCandidateSink
    {
        public List<DashboardMileageReading> Readings { get; } = [];
        public Task OfferAsync(IntakeReceipt receipt, DashboardMileageReading reading, CancellationToken cancellationToken)
        {
            Readings.Add(reading);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeArtifacts : IIntakeArtifactStore
    {
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(Image);
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash, Stream content,
            long contentLength, DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FailOnceArtifacts : IIntakeArtifactStore
    {
        private bool failed;
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
        {
            if (!failed) { failed = true; throw new IOException(); }
            return Task.FromResult<ReadOnlyMemory<byte>?>(Image);
        }
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash, Stream content,
            long contentLength, DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class MissingArtifacts : IIntakeArtifactStore
    {
        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) => Task.FromResult<ReadOnlyMemory<byte>?>(null);
        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> StoreAsync(string contentHash, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StagedArtifactInventoryItem> StageAsync(Guid stagedReceiptId, string contentHash, Stream content,
            long contentLength, DateTimeOffset firstSeenAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
