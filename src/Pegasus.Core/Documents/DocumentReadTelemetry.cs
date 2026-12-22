using System.Diagnostics;

namespace Pegasus.Core.Documents;

/// <summary>
/// Allowlisted server-side timing spans for document preview work. The names
/// describe only a bounded operation phase; callers must not add document,
/// case, actor, URL, file-name, token, or content values as tags.
/// </summary>
public static class DocumentReadTelemetry
{
    public const string ActivitySourceName = "Pegasus.Documents";

    private static readonly ActivitySource Source = new(ActivitySourceName);
    private static readonly AsyncLocal<int> PreviewDepth = new();

    private static readonly HashSet<string> AllowedPhases = new(StringComparer.Ordinal)
    {
        "web.case.main",
        "web.workcentre.resource",
        "web.workcentre.result",
        "web.workcentre.main",
        "web.workcentre.attention",
        "web.workcentre.newcases",
        "web.workcentre.systemactions",
        "web.workcentre.aijobs",
        "web.workcentre.activity",
        "web.workcentre.refresh.resource",
        "web.workcentre.refresh.result",
        "web.workcentre.refresh.main",
        "web.case.frame",
        "web.case.workspace",
        "web.case.direct-sections",
        "web.case.engineer-sections",
        "web.case.extras",
        "web.case.commit",
        "web.case.resource",
        "web.case.result",
        "web.case.section.resource",
        "web.case.section.result",
        "web.auth.validation",
        "web.shell.notifications",
        "report.renderer.initialize",
        "report.artifact",
        "report.freeze",
        "report.freeze.lookup",
        "report.freeze.inputs",
        "report.freeze.record",
        "report.freeze.lock",
        "report.freeze.replay",
        "report.freeze.sources",
        "report.freeze.signatory",
        "report.custody.lookup",
        "report.compose",
        "report.custody.record",
        "report.custody.confirm",
        "report.custody.lock",
        "report.custody.publish",
        "report.confirm",
        "report.confirm.lock",
        "report.batch.dispose",
        "report.gate.wait",
        "report.estimate.render",
        "report.custody.stage",
        "report.custody.box",
        "report.photos.prepare",
        "report.pdf.generate",
        "db.connection.open",
        "web.case.fragment.vehicle",
        "web.case.fragment.valuation",
        "web.case.fragment.files",
        "web.case.fragment.notes",
        "web.case.fragment.queries",
        "web.case.fragment.tasks",
        "web.case.fragment.alerts",
        "web.case.fragment.alert-check",
        "web.case.fragment.estimate",
        "web.case.fragment.original-report",
        "document.preview",
        "document.preparation.lookup",
        "document.thumbnail.open",
        "document.original.open",
        "document.provider.gate",
        "document.provider.read",
        "document.original.cache.read",
        "document.original.cache.write",
        "document.content.verify",
        "document.thumbnail.cache.read",
        "document.thumbnail.cache.write",
        "document.thumbnail.render",
        "document.thumbnail.render.gate",
        "document.thumbnail.decode.gate",
        "document.rendition.open",
        "document.rendition.render.gate"
    };

    public static Activity? Start(string phase)
    {
        if (!IsAllowedPhase(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "The telemetry phase is not allowlisted.");
        }

        var previous = Activity.Current;
        var activity = Source.StartActivity(phase, ActivityKind.Internal);
        // Event-only spans have no dependency id to join. Inside a report they
        // must not become the parent of an SDK dependency.
        if (!phase.StartsWith("report.", StringComparison.Ordinal)
            && (PreviewDepth.Value > 0 || FindReport(previous) is not null))
        {
            Activity.Current = previous;
        }
        return activity;
    }

    private static Activity? ReportParent()
    {
        var parent = Activity.Current;
        while (parent is not null && parent.Source.Name == ActivitySourceName
            && !parent.DisplayName.StartsWith("report.", StringComparison.Ordinal))
        {
            parent = parent.Parent;
        }
        return parent;
    }

    /// <summary>Starts one report artifact under the nearest exported parent.</summary>
    public static IDisposable? StartReportArtifact(string kind)
    {
        if (!Source.HasListeners()) return null;
        var previous = Activity.Current;
        Activity.Current = ReportParent();
        var activity = Start("report.artifact");
        if (activity is null)
        {
            Activity.Current = previous;
            return null;
        }
        activity.SetTag("artifact.kind", kind);
        return new ReportActivityScope(activity, previous);
    }

    // One report batch spans all companion artifacts. Its disposal runs
    // after the last artifact and belongs to the request, with no kind.
    internal static IAsyncDisposable TimeReportBatch(IAsyncDisposable batch) =>
        Source.HasListeners() ? new ReportBatch(batch) : batch;

    private sealed class ReportBatch(IAsyncDisposable batch) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            var start = Stopwatch.GetTimestamp();
            // The underlying scope clears AsyncLocals in the caller's flow.
            // Only the wait for outstanding publishes can cross an async boundary.
            ValueTask completion;
            try { completion = batch.DisposeAsync(); }
            catch
            {
                RecordDispose(start, failed: true);
                throw;
            }
            return FinishAsync(completion, start);
        }

        private static async ValueTask FinishAsync(ValueTask completion, long start)
        {
            var failed = false;
            try { await completion.ConfigureAwait(false); }
            catch { failed = true; throw; }
            finally { RecordDispose(start, failed); }
        }

        private static void RecordDispose(long start, bool failed)
        {
            var previous = Activity.Current;
            Activity.Current = ReportParent();
            try { Record("report.batch.dispose", Stopwatch.GetElapsedTime(start), failed); }
            finally { Activity.Current = previous; }
        }
    }

    /// <summary>Times a preview as an event without making it an SDK dependency's parent.</summary>
    public static PreviewActivityScope? StartPreviewPhase(string phase)
    {
        if (!Source.HasListeners()) return null;
        var previous = Activity.Current;
        var parent = previous;
        while (parent is not null && parent.Source.Name == ActivitySourceName)
        {
            parent = parent.Parent;
        }
        Activity.Current = parent;
        var activity = Start(phase);
        Activity.Current = parent;
        if (activity is null)
        {
            Activity.Current = previous;
            return null;
        }
        PreviewDepth.Value++;
        return new PreviewActivityScope(activity, previous);
    }

    public sealed class PreviewActivityScope(Activity activity, Activity? previous) : IDisposable
    {
        public Activity Activity { get; } = activity;
        public void Dispose()
        {
            Activity.Dispose();
            PreviewDepth.Value--;
            Activity.Current = previous;
        }
    }

    private sealed class ReportActivityScope(Activity activity, Activity? previous) : IDisposable
    {
        public void Dispose()
        {
            activity.Dispose();
            Activity.Current = previous;
        }
    }

    private static Activity? FindReport(Activity? activity)
    {
        for (var parent = activity; parent is not null; parent = parent.Parent)
        {
            if (parent.Source.Name == ActivitySourceName && parent.DisplayName == "report.artifact") return parent;
        }
        return null;
    }

    /// <summary>Starts a phase only within a report artifact, carrying its kind.</summary>
    public static Activity? StartReportPhase(string phase)
    {
        for (var parent = Activity.Current; parent is not null; parent = parent.Parent)
        {
            if (parent.DisplayName == "report.artifact" && parent.GetTagItem("artifact.kind") is string kind)
            {
                var activity = Start(phase);
                activity?.SetTag("artifact.kind", kind);
                return activity;
            }
        }
        return null;
    }

    /// <summary>
    /// Counts cache outcomes for the current report photo preparation, and
    /// among its hits the photos printed from kept print pictures without
    /// their source being read.
    /// </summary>
    public sealed class PhotoCounts
    {
        private int hits;
        private int misses;
        private int keptHits;
        public void Record(bool hit)
        {
            if (hit) Interlocked.Increment(ref hits);
            else Interlocked.Increment(ref misses);
        }
        public void RecordKept() => Interlocked.Increment(ref keptHits);
        public int Hits => Volatile.Read(ref hits);
        public int Misses => Volatile.Read(ref misses);
        public int KeptHits => Volatile.Read(ref keptHits);
    }

    public static void RecordPhotoCache(bool hit)
    {
        for (var parent = Activity.Current; parent is not null; parent = parent.Parent)
        {
            if (parent.GetCustomProperty("report.photo.counts") is PhotoCounts counts)
            {
                counts.Record(hit);
                return;
            }
        }
    }

    /// <summary>
    /// Counts a photo the current report printed from its kept print pictures,
    /// its source not read. The photo is a cache hit as well.
    /// </summary>
    public static void RecordPhotoKept()
    {
        for (var parent = Activity.Current; parent is not null; parent = parent.Parent)
        {
            if (parent.GetCustomProperty("report.photo.counts") is PhotoCounts counts)
            {
                counts.RecordKept();
                return;
            }
        }
    }

    /// <summary>
    /// Records a phase that has already finished. The activity starts
    /// <paramref name="duration"/> before now and stops at once, so the bridge
    /// reports the measured time under the current parent. Used where the
    /// duration is handed over by a framework callback that fires after the
    /// work, such as a database connection opening.
    /// </summary>
    public static void Record(string phase, TimeSpan duration, bool failed = false)
    {
        if (!IsAllowedPhase(phase))
        {
            throw new ArgumentOutOfRangeException(nameof(phase), phase, "The telemetry phase is not allowlisted.");
        }

        // CreateActivity, Start and Stop keep the ordinary parent handling, so
        // the ambient activity is current again once the phase has stopped.
        if (Source.CreateActivity(phase, ActivityKind.Internal) is not { } activity)
        {
            return;
        }

        var end = DateTime.UtcNow;
        activity.SetStartTime(end - (duration < TimeSpan.Zero ? TimeSpan.Zero : duration));
        activity.Start();
        if (failed)
        {
            activity.SetStatus(ActivityStatusCode.Error);
        }
        activity.SetEndTime(end);
        activity.Stop();
    }

    /// <summary>
    /// Whether a phase is safe for the document-read telemetry bridge to emit.
    /// </summary>
    public static bool IsAllowedPhase(string phase) => AllowedPhases.Contains(phase);
}
