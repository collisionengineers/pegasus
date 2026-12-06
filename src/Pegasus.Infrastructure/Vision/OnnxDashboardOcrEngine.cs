using System.Diagnostics;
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
    private DashboardOcrEngine? engine;

    public OnnxDashboardOcrEngine() : this(CreateEngine, PictureTimeLimit, EngineWaitLimit) { }

    internal OnnxDashboardOcrEngine(Func<DashboardOcrEngine> createEngine, TimeSpan timeLimit, TimeSpan? waitLimit = null)
    {
        this.createEngine = createEngine;
        this.timeLimit = timeLimit;
        this.waitLimit = waitLimit ?? EngineWaitLimit;
    }

    private static DashboardOcrEngine CreateEngine()
    {
        var models = DashboardVisionModels.LoadVerified();
        return new DashboardOcrEngine(models.Detection, models.Recognition);
    }

    public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
    {
        if (!gate.Wait(waitLimit, cancellationToken))
            throw new DashboardReaderBusyException();
        try
        {
            var started = Stopwatch.GetTimestamp();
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
                    if (Stopwatch.GetElapsedTime(started) >= timeLimit)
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
