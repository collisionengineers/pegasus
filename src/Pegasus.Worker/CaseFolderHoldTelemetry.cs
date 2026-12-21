using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Pegasus.Core.Custody;

namespace Pegasus.Worker;

/// <summary>A MetricTelemetry observation is retained by the SDK's adaptive sampling.</summary>
internal sealed class CaseFolderHoldTelemetry(TelemetryClient telemetry) : ICaseFolderHoldSignal
{
    public void Active(Guid caseId)
    {
        var metric = new MetricTelemetry("Pegasus.CaseFolderHold.Active", 1);
        metric.Properties["CaseId"] = caseId.ToString("D");
        telemetry.TrackMetric(metric);
    }
}
