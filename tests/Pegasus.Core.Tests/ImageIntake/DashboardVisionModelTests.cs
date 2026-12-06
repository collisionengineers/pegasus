using Pegasus.Infrastructure.Vision;
using Pegasus.Core.ImageIntake;
using SkiaSharp;
using System.Buffers.Binary;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class DashboardVisionModelTests
{
    private static readonly byte[] CorruptImage = [1, 2, 3];
    [Fact]
    public void EmbeddedDashboardModelsMatchTheirPins()
    {
        var models = DashboardVisionModels.LoadVerified();
        Assert.Equal(9_929_594, models.Detection.Length);
        Assert.Equal(21_234_383, models.Recognition.Length);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 40)]
    [InlineData(40, 1)]
    public void TinyImagesDeclineWithoutBuildingZeroSizedViews(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var models = DashboardVisionModels.LoadVerified();
        using var engine = new DashboardOcrEngine(models.Detection, models.Recognition);
        Assert.Empty(engine.Recognize(encoded.ToArray()));
    }

    [Fact]
    public void ImageHeaderOverThePlateReaderLimitIsRefusedBeforeDecode()
    {
        using var bitmap = new SKBitmap(1, 1);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var bytes = encoded.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), 10_000);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), 5_001);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29, 4), Crc32(bytes.AsSpan(12, 17)));
        var failure = Assert.Throws<DashboardImageException>(() => DashboardOcrEngine.DecodeOriented(bytes, CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.ImageDimensionsExcessive, failure.Reason);
    }

    [Fact]
    public void CorruptImageIsARecognitionFailureRatherThanNoCandidate()
    {
        var failure = Assert.Throws<DashboardImageException>(() => DashboardOcrEngine.DecodeOriented(CorruptImage, CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.RecognitionFailure, failure.Reason);
    }

    [Fact]
    public void AFailedModelLoadDoesNotPoisonTheNextPicture()
    {
        var calls = 0;
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            if (++calls == 1) throw new InvalidOperationException();
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60));
        var bytes = TinyPng();
        Assert.Throws<InvalidOperationException>(() => engine.Recognize(bytes, CancellationToken.None));
        Assert.Empty(engine.Recognize(bytes, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void CallerCancellationDoesNotBecomeAPermanentPictureOutcome()
    {
        using var engine = new OnnxDashboardOcrEngine();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => engine.Recognize(CorruptImage, cancelled.Token));
    }

    [Fact]
    public void DeadlineIsReportedAsThePictureTimeout()
    {
        var factoryCalled = false;
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            factoryCalled = true;
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.Zero);
        var failure = Assert.Throws<DashboardImageException>(() => engine.Recognize(TinyPng(), CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.TimedOut, failure.Reason);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void ModelLoadOverrunTimesOutButTheLoadedEngineIsReused()
    {
        var clock = new ManualTimestamp();
        var calls = 0;
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            calls++;
            var models = DashboardVisionModels.LoadVerified();
            var loaded = new DashboardOcrEngine(models.Detection, models.Recognition);
            clock.Advance(TimeSpan.FromSeconds(61));
            return loaded;
        }, TimeSpan.FromSeconds(60), timeProvider: clock);
        var bytes = TinyPng();
        var failure = Assert.Throws<DashboardImageException>(() => engine.Recognize(bytes, CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.TimedOut, failure.Reason);
        Assert.Empty(engine.Recognize(bytes, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RecognitionReturningAfterTheDeadlineIsNotReturned()
    {
        // The fourth timestamp is read after the engine's Recognize returns.
        var clock = new ManualTimestamp { AdvanceOnRead = 4 };
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60), timeProvider: clock);
        var failure = Assert.Throws<DashboardImageException>(() => engine.Recognize(TinyPng(), CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.TimedOut, failure.Reason);
        Assert.Equal(4, clock.Reads);
    }

    [Fact]
    public async Task ConcurrentPicturesShareOneSerialisedEngine()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var calls = 0;
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            release.Wait();
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60));
        var bytes = TinyPng();
        var first = Task.Factory.StartNew(() => engine.Recognize(bytes, CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<IReadOnlyList<DashboardTextLine>>[] others = [];
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            others = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
            {
                return engine.Recognize(bytes, CancellationToken.None);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Assert.True(SpinWait.SpinUntil(() => engine.WaitingCount == 3, TimeSpan.FromSeconds(15)));
            Assert.All(others, task => Assert.False(task.IsCompleted));
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { release.Set(); }
        var results = await Task.WhenAll(others.Append(first));
        Assert.Equal(4, results.Length);
        Assert.All(results, result => Assert.Empty(result));
        Assert.Empty(engine.Recognize(bytes, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExpiredSlotWaitReturnsRetryableBusyFailure()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            entered.Set();
            release.Wait();
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60), TimeSpan.Zero);
        var bytes = TinyPng();
        var first = Task.Factory.StartNew(() => engine.Recognize(bytes, CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            Assert.Throws<DashboardReaderBusyException>(() => engine.Recognize(bytes, CancellationToken.None));
        }
        finally { release.Set(); }
        Assert.Empty(await first);
    }

    private static byte[] TinyPng()
    {
        using var bitmap = new SKBitmap(1, 1);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private sealed class ManualTimestamp : TimeProvider
    {
        private long timestamp;
        public int Reads { get; private set; }
        public int AdvanceOnRead { get; init; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            Reads++;
            if (Reads == AdvanceOnRead) Advance(TimeSpan.FromSeconds(61));
            return timestamp;
        }
        public void Advance(TimeSpan amount) => timestamp += amount.Ticks;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }
}
