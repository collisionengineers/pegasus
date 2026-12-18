using System.Diagnostics;
using Microsoft.ApplicationInsights;
using Microsoft.ApplicationInsights.DataContracts;
using Pegasus.Core.Documents;

namespace Pegasus.Web;

/// <summary>
/// Sends the bounded document-read phase timings through the application's
/// existing Application Insights pipeline. The pipeline retains its configured
/// initializers and sampling; this bridge supplies no document identifiers or
/// content-derived fields.
/// </summary>
public sealed class DocumentReadTelemetryBridge : IDisposable
{
    private const string DurationEventName = "Pegasus.Document.Read";

    private readonly TelemetryClient telemetryClient;
    private readonly ActivityListener listener;

    public DocumentReadTelemetryBridge(TelemetryClient telemetryClient)
    {
        this.telemetryClient = telemetryClient;
        listener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(
                    source.Name,
                    DocumentReadTelemetry.ActivitySourceName,
                    StringComparison.Ordinal),
            // Only report timings carry allowlisted kind and count tags.
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                !this.telemetryClient.IsEnabled() ? ActivitySamplingResult.None
                    : options.Name.StartsWith("report.", StringComparison.Ordinal)
                        ? ActivitySamplingResult.AllData
                        : ActivitySamplingResult.PropagationData,
            ActivityStopped = TrackDuration
        };
        ActivitySource.AddActivityListener(listener);
    }

    private void TrackDuration(Activity activity)
    {
        if (!telemetryClient.IsEnabled()
            || !DocumentReadTelemetry.IsAllowedPhase(activity.DisplayName))
        {
            return;
        }

        if (IsReportDependency(activity.DisplayName)
            && (activity.DisplayName is not ("report.photos.prepare" or "report.pdf.generate")
                || activity.GetTagItem("artifact.kind") is not null))
        {
            TrackReportDependency(activity);
            return;
        }

        // EventTelemetry participates in the application's existing adaptive
        // sampling. MetricTelemetry is always retained by the SDK, so one
        // metric per phase would create an unsampled ingestion path.
        var telemetry = new EventTelemetry(DurationEventName)
        {
            Timestamp = activity.StartTimeUtc
        };
        telemetry.Properties["phase"] = activity.DisplayName;
        telemetry.Metrics["durationMs"] = activity.Duration.TotalMilliseconds;
        telemetry.Context.Operation.Id = activity.TraceId.ToHexString();
        if (activity.ParentId is { } parentId)
        {
            telemetry.Context.Operation.ParentId = parentId;
        }

        telemetryClient.TrackEvent(telemetry);
    }

    private static bool IsReportDependency(string name) => name is
        "report.artifact" or "report.gate.wait" or "report.photos.prepare" or "report.pdf.generate"
        or "report.estimate.render" or "report.custody.stage" or "report.custody.box"
        or "report.freeze.lookup" or "report.freeze.record"
        or "report.freeze" or "report.freeze.inputs" or "report.freeze.lock" or "report.freeze.replay"
        or "report.freeze.sources" or "report.freeze.signatory" or "report.custody.lookup" or "report.compose"
        or "report.custody.record" or "report.custody.confirm" or "report.custody.lock" or "report.custody.publish"
        or "report.confirm" or "report.confirm.lock" or "report.batch.dispose";

    private void TrackReportDependency(Activity activity)
    {
        var telemetry = new DependencyTelemetry
        {
            Name = activity.DisplayName,
            Type = "Pegasus.Report",
            Id = activity.SpanId.ToHexString(),
            Success = activity.Status != ActivityStatusCode.Error,
            Timestamp = activity.StartTimeUtc,
            Duration = activity.Duration,
        };
        telemetry.Context.Operation.Id = activity.TraceId.ToHexString();
        if (activity.ParentSpanId != default)
        {
            telemetry.Context.Operation.ParentId = activity.ParentSpanId.ToHexString();
        }
        if (activity.GetTagItem("artifact.kind") is string kind
            && kind is "AssessmentReport" or "FeeNote" or "RepairSpecification" or "ImagePack" or "PrincipalInvoice")
        {
            telemetry.Properties["artifact.kind"] = kind;
        }
        foreach (var key in PhotoCountKeys)
        {
            if (activity.GetTagItem(key) is int count && count >= 0)
            {
                telemetry.Properties[key] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        telemetryClient.TrackDependency(telemetry);
    }

    private static readonly string[] PhotoCountKeys =
        ["photo.count", "photo.cache_hits", "photo.cache_misses", "photo.kept_hits"];

    public void Dispose() => listener.Dispose();
}
