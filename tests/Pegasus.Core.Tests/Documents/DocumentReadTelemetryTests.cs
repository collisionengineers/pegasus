using System.Diagnostics;
using Pegasus.Core.Documents;

namespace Pegasus.Core.Tests.Documents;

public sealed class DocumentReadTelemetryTests
{
    [Fact]
    public void RecordProducesAnActivityOfTheGivenDurationUnderTheCurrentParent()
    {
        // An ActivitySource and its listeners are process-wide and this
        // assembly runs its classes in parallel, so the listener keeps to the
        // spans rooted in this test's own scope.
        var stopped = new List<Activity>();
        using var scope = new Activity(nameof(RecordProducesAnActivityOfTheGivenDurationUnderTheCurrentParent))
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        using var listener = Listen(scope, stopped);
        var duration = TimeSpan.FromMilliseconds(250);
        var before = DateTime.UtcNow;

        DocumentReadTelemetry.Record("db.connection.open", duration);

        var activity = Assert.Single(stopped);
        Assert.Equal("db.connection.open", activity.DisplayName);
        Assert.Same(scope, activity.Parent);
        Assert.Same(scope, Activity.Current);
        Assert.True(activity.IsStopped);
        Assert.InRange(activity.Duration, duration, duration + TimeSpan.FromSeconds(1));
        // It started 250 ms before it was recorded, not when Record was called.
        Assert.True(activity.StartTimeUtc <= before);
        Assert.Empty(activity.TagObjects);
    }

    [Fact]
    public void RecordTreatsANegativeDurationAsZero()
    {
        var stopped = new List<Activity>();
        using var scope = new Activity(nameof(RecordTreatsANegativeDurationAsZero))
            .SetIdFormat(ActivityIdFormat.W3C)
            .Start();
        using var listener = Listen(scope, stopped);

        DocumentReadTelemetry.Record("db.connection.open", TimeSpan.FromSeconds(-3));

        var activity = Assert.Single(stopped);
        Assert.InRange(activity.Duration, TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("db.connection.open")]
    [InlineData("web.workcentre.attention")]
    [InlineData("web.workcentre.newcases")]
    [InlineData("web.workcentre.systemactions")]
    [InlineData("web.workcentre.aijobs")]
    [InlineData("report.artifact")]
    [InlineData("report.gate.wait")]
    [InlineData("report.estimate.render")]
    [InlineData("report.custody.stage")]
    [InlineData("report.custody.box")]
    [InlineData("report.photos.prepare")]
    [InlineData("report.pdf.generate")]
    public void EveryPhaseTheDiagnosticsLaneAddsIsAllowlisted(string phase)
    {
        Assert.True(DocumentReadTelemetry.IsAllowedPhase(phase));
        // Neither entry point refuses it.
        DocumentReadTelemetry.Start(phase)?.Dispose();
        DocumentReadTelemetry.Record(phase, TimeSpan.Zero);
    }

    [Fact]
    public async Task PhotoCacheCountsAreScopedToTheirReportAndSafeAcrossConcurrentReads()
    {
        var stopped = new List<Activity>();
        using var scope = new Activity(nameof(PhotoCacheCountsAreScopedToTheirReportAndSafeAcrossConcurrentReads))
            .SetIdFormat(ActivityIdFormat.W3C).Start();
        using var listener = Listen(scope, stopped);
        using var artifact = DocumentReadTelemetry.StartReportArtifact("AssessmentReport");
        using var photos = DocumentReadTelemetry.StartReportPhase("report.photos.prepare");
        Assert.NotNull(photos);
        var counts = new DocumentReadTelemetry.PhotoCounts();
        photos.SetCustomProperty("report.photo.counts", counts);

        await Task.WhenAll(
            Task.Run(() => DocumentReadTelemetry.RecordPhotoCache(hit: true)),
            Task.Run(() => DocumentReadTelemetry.RecordPhotoCache(hit: false)),
            Task.Run(() => DocumentReadTelemetry.RecordPhotoKept()));

        Assert.Equal(1, counts.Hits);
        Assert.Equal(1, counts.Misses);
        Assert.Equal(1, counts.KeptHits);
        Assert.Equal("AssessmentReport", photos.GetTagItem("artifact.kind"));
    }

    [Fact]
    public async Task OverlappingReportPhotoCountsStayIsolatedFromEachOtherAndUnrelatedReads()
    {
        var stopped = new List<Activity>();
        using var scope = new Activity(nameof(OverlappingReportPhotoCountsStayIsolatedFromEachOtherAndUnrelatedReads))
            .SetIdFormat(ActivityIdFormat.W3C).Start();
        using var listener = Listen(scope, stopped);
        var entered = 0;
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<(int Hits, int Misses, int KeptHits)> PrepareAsync(int hits, int misses, int keptHits)
        {
            using var artifact = DocumentReadTelemetry.StartReportArtifact("AssessmentReport");
            using var photos = DocumentReadTelemetry.StartReportPhase("report.photos.prepare");
            Assert.NotNull(photos);
            var counts = new DocumentReadTelemetry.PhotoCounts();
            photos.SetCustomProperty("report.photo.counts", counts);
            if (Interlocked.Increment(ref entered) == 2) bothEntered.SetResult();
            await release.Task;
            for (var index = 0; index < hits; index++) DocumentReadTelemetry.RecordPhotoCache(hit: true);
            for (var index = 0; index < misses; index++) DocumentReadTelemetry.RecordPhotoCache(hit: false);
            for (var index = 0; index < keptHits; index++) DocumentReadTelemetry.RecordPhotoKept();
            return (counts.Hits, counts.Misses, counts.KeptHits);
        }
        var first = Task.Run(() => PrepareAsync(2, 1, 1));
        var second = Task.Run(() => PrepareAsync(1, 3, 0));
        await bothEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        DocumentReadTelemetry.RecordPhotoCache(hit: true);
        DocumentReadTelemetry.RecordPhotoKept();
        release.SetResult();
        Assert.Equal((2, 1, 1), await first);
        Assert.Equal((1, 3, 0), await second);
    }

    [Fact]
    public void AnUnknownPhaseIsRefusedByBothEntryPoints()
    {
        Assert.False(DocumentReadTelemetry.IsAllowedPhase("db.connection.closed"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentReadTelemetry.Start("db.connection.closed"));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DocumentReadTelemetry.Record("db.connection.closed", TimeSpan.FromMilliseconds(5)));
    }

    private static ActivityListener Listen(Activity scope, List<Activity> stopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DocumentReadTelemetry.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == scope.TraceId)
                {
                    lock (stopped) { stopped.Add(activity); }
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
