using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Vision;

/// <summary>The sessions are loaded only when a switched-on reading is first requested.</summary>
public sealed class OnnxDashboardOcrEngine : IDashboardOcrEngine, IDisposable
{
    internal static readonly TimeSpan PictureTimeLimit = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan EngineWaitLimit = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<DashboardOcrEngine> createEngine;
    private readonly TimeSpan timeLimit;
    private readonly TimeSpan waitLimit;
    private readonly TimeProvider timeProvider;
    private int waitingCount;
    private DashboardOcrEngine? engine;
    internal int WaitingCount => Volatile.Read(ref waitingCount);

    public OnnxDashboardOcrEngine() : this(CreateEngine, PictureTimeLimit, EngineWaitLimit) { }

    internal OnnxDashboardOcrEngine(Func<DashboardOcrEngine> createEngine, TimeSpan timeLimit,
        TimeSpan? waitLimit = null, TimeProvider? timeProvider = null)
    {
        this.createEngine = createEngine;
        this.timeLimit = timeLimit;
        this.waitLimit = waitLimit ?? EngineWaitLimit;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    private static DashboardOcrEngine CreateEngine()
    {
        var models = DashboardVisionModels.LoadVerified();
        return new DashboardOcrEngine(models.Detection, models.Recognition);
    }

    public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
    {
        if (!gate.Wait(0, cancellationToken))
        {
            Interlocked.Increment(ref waitingCount);
            try
            {
                if (!gate.Wait(waitLimit, cancellationToken)) throw new DashboardReaderBusyException();
            }
            finally { Interlocked.Decrement(ref waitingCount); }
        }
        try
        {
            var started = timeProvider.GetTimestamp();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(timeLimit);
            try
            {
                // A native model call cannot be interrupted. Check between
                // stages and again on return, discarding an overrun result.
                CheckDeadline();
                engine ??= createEngine();
                CheckDeadline();
                var lines = engine.Recognize(imageBytes, budget.Token);
                CheckDeadline();
                return lines;

                void CheckDeadline()
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (timeProvider.GetElapsedTime(started) >= timeLimit)
                        throw new DashboardImageException(DashboardDeclineReason.TimedOut);
                    budget.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new DashboardImageException(DashboardDeclineReason.TimedOut);
            }
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        engine?.Dispose();
        gate.Dispose();
    }
}
