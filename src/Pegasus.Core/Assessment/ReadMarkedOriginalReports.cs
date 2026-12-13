using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Assessment;

/// <summary>One marked original report whose printed values have still to be read.</summary>
public sealed record UnreadOriginalReport(
    Guid CaseId,
    Guid OccurrenceId,
    Guid DocumentId,
    Guid VersionId,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256);

/// <summary>The marked original reports the Worker reads, and where it records what they printed.</summary>
public interface IUnreadOriginalReports
{
    /// <summary>
    /// Confirmed, current original reports with no recorded reading, and
    /// scans whose text has since been read, newest first, at most
    /// <paramref name="maximumItems"/>.
    /// </summary>
    Task<IReadOnlyList<UnreadOriginalReport>> ListAsync(int maximumItems, CancellationToken cancellationToken);

    /// <summary>
    /// Records how the reading ended and the values it gives, never in place
    /// of one somebody typed or cleared. The Case's own fields, its version
    /// and its state are not changed. False, with nothing recorded, when the
    /// report was unmarked, replaced, removed or read meanwhile.
    /// </summary>
    Task<bool> RecordAsync(UnreadOriginalReport report, OriginalReportRead read, CancellationToken cancellationToken);

    /// <summary>A report not read this time: it is not listed again for a while.</summary>
    void Defer(Guid versionId);
}

/// <param name="Read">Reports whose printed values were recorded.</param>
/// <param name="NotRead">
/// Reports recorded as having none: not a report Pegasus recognises, a scan
/// with no text yet, or a file it cannot open.
/// </param>
/// <param name="Failures">Reports whose reading failed for now; they are read again later.</param>
public sealed record ReadMarkedOriginalReportsResult(
    int Candidates,
    int Read,
    int NotRead,
    int Failures,
    string? FirstFailure);

/// <summary>
/// Reads each marked original report nobody has read: one filed as the
/// original report at intake, one marked before its figures were kept, one
/// whose reading failed when it was marked, and a scan once its text has been
/// read. It runs as the system worker, in the Worker's sweep, whose time
/// budget may end it during a report: that report is read again later.
/// </summary>
public sealed class ReadMarkedOriginalReports(
    IUnreadOriginalReports reports,
    IReadLogicalDocumentVersion documents,
    IReadOriginalReport originalReport)
{
    public const string ActorId = "original-report-reading";

    private readonly IUnreadOriginalReports reports =
        reports ?? throw new ArgumentNullException(nameof(reports));
    private readonly IReadLogicalDocumentVersion documents =
        documents ?? throw new ArgumentNullException(nameof(documents));
    private readonly IReadOriginalReport originalReport =
        originalReport ?? throw new ArgumentNullException(nameof(originalReport));

    public async Task<ReadMarkedOriginalReportsResult> ExecuteAsync(
        int maximumItems,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var actor = ActionActor.SystemWorker(ActorId);
        var listed = await reports.ListAsync(maximumItems, cancellationToken);
        var readCount = 0;
        var notRead = 0;
        var failures = 0;
        string? firstFailure = null;
        foreach (var report in listed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var read = await ReadAsync(actor, report, cancellationToken);
                if (read.State is not { } state)
                {
                    failures++;
                    reports.Defer(report.VersionId);
                    continue;
                }

                if (!await reports.RecordAsync(report, read, cancellationToken))
                {
                    continue;
                }

                if (state == OriginalReportReadState.Read)
                {
                    readCount++;
                }
                else
                {
                    notRead++;
                }

                if (state == OriginalReportReadState.AwaitingOcr)
                {
                    reports.Defer(report.VersionId);
                }
            }
            catch (Exception exception) when (IsRecoverable(exception, cancellationToken))
            {
                failures++;
                firstFailure ??= exception.GetType().Name;
                reports.Defer(report.VersionId);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // The run ended during this report. It waits, so one that is
                // always slow does not keep the older ones from being read.
                reports.Defer(report.VersionId);
                throw;
            }
        }

        return new(listed.Count, readCount, notRead, failures, firstFailure);
    }

    private async Task<OriginalReportRead> ReadAsync(
        ActionActor actor,
        UnreadOriginalReport report,
        CancellationToken cancellationToken)
    {
        if (report.ContentLength is <= 0 or > ReadOriginalReport.MaximumDocumentBytes)
        {
            return new(OriginalReportReadState.Unreadable);
        }

        await using var document = await documents.OpenAsync(
            new(actor, report.DocumentId, report.VersionId, IntakeAssetId: null,
                report.CaseId, IntakeReceiptId: null, report.Sha256, report.ContentLength),
            cancellationToken);
        var content = await EstimateFormats.ReadVerifiedAsync(
            document, report.ContentLength, report.Sha256, cancellationToken);
        return await originalReport.ForContentAsync(report.FileName, report.MediaType, content, cancellationToken);
    }

    private static bool IsRecoverable(Exception exception, CancellationToken cancellationToken) =>
        IntakeExceptionPolicy.IsRecoverable(exception)
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);
}
