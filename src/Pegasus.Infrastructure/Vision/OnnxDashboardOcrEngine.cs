using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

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
            throw new IntakeDependencyUnavailableException("The dashboard reader is busy.");
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(timeLimit);
            try
            {
                engine ??= createEngine();
                return engine.Recognize(imageBytes, budget.Token);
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
