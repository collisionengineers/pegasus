using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Vision;

/// <summary>The sessions are loaded only when a switched-on reading is first requested.</summary>
public sealed class OnnxDashboardOcrEngine : IDashboardOcrEngine, IDisposable
{
    private readonly Lazy<DashboardOcrEngine> engine = new(() =>
    {
        var models = DashboardVisionModels.LoadVerified();
        return new DashboardOcrEngine(models.Detection, models.Recognition);
    });

    public IReadOnlyList<DashboardTextLine> Recognize(ReadOnlyMemory<byte> imageBytes) => engine.Value.Recognize(imageBytes);

    public void Dispose()
    {
        if (engine.IsValueCreated) engine.Value.Dispose();
    }
}
