using Pegasus.Infrastructure.Vision;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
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
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromMilliseconds(1));
        var failure = Assert.Throws<DashboardImageException>(() => engine.Recognize(TinyPng(), CancellationToken.None));
        Assert.Equal(DashboardDeclineReason.TimedOut, failure.Reason);
    }

    [Fact]
    public async Task ConcurrentPicturesShareOneSerialisedEngine()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var waiting = new CountdownEvent(3);
        var calls = 0;
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            Interlocked.Increment(ref calls);
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60));
        var bytes = TinyPng();
        var first = Task.Factory.StartNew(() => engine.Recognize(bytes, CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
        var others = Enumerable.Range(0, 3).Select(_ => Task.Factory.StartNew(() =>
        {
            waiting.Signal();
            return engine.Recognize(bytes, CancellationToken.None);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        try
        {
            Assert.True(waiting.Wait(TimeSpan.FromSeconds(15)));
            await Task.Delay(100);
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
    public async Task BusyEngineEventuallyReturnsRetryableFailure()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var engine = new OnnxDashboardOcrEngine(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            var models = DashboardVisionModels.LoadVerified();
            return new DashboardOcrEngine(models.Detection, models.Recognition);
        }, TimeSpan.FromSeconds(60), TimeSpan.FromMilliseconds(50));
        var bytes = TinyPng();
        var first = Task.Factory.StartNew(() => engine.Recognize(bytes, CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
        try
        {
            Assert.Throws<IntakeDependencyUnavailableException>(() => engine.Recognize(bytes, CancellationToken.None));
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
