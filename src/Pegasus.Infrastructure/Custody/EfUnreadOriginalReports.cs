using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// The marked original reports the Worker still has to read. A scan waits
/// with its state recorded and is listed once a reading of the same bytes
/// has text, whenever that arrived, so nothing has to clear the state.
/// </summary>
/// <remarks>
/// A report whose read failed for now is deferred: this process does not list
/// it again for <see cref="DeferInterval"/> (<see cref="DeferredVersionSet"/>).
/// </remarks>
internal sealed class EfUnreadOriginalReports(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    TimeProvider timeProvider) : IUnreadOriginalReports
{
    private static readonly TimeSpan DeferInterval = TimeSpan.FromMinutes(10);

    private readonly DeferredVersionSet deferred = new(timeProvider, DeferInterval);

    public async Task<IReadOnlyList<UnreadOriginalReport>> ListAsync(
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        var skipped = deferred.Current(timeProvider.GetUtcNow());

        // Deferred versions are skipped here rather than sent to SQL: the
        // query asks for enough rows to fill the run past every one of them.
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (
                from occurrence in db.Set<DocumentOccurrenceEntity>().AsNoTracking()
                join version in db.Set<DocumentVersionEntity>().AsNoTracking()
                    on occurrence.VersionId equals version.Id
                where occurrence.SemanticRole == DocumentSemanticRole.AuditReport
                    && version.CustodyStatus == DocumentCustodyStatus.Confirmed
                    && version.IsCurrent
                    && !version.IsLogicallyRemoved
                    && (occurrence.OriginalReportReadState == null
                        || (occurrence.OriginalReportReadState == OriginalReportReadState.AwaitingOcr
                            && db.Set<IntakeOcrOperationEntity>().Any(ocr =>
                                ocr.ResultJson != null
                                // Intake records the hash in capitals, custody in lower case.
                                && EF.Functions.Collate(ocr.SourceSha256, "Latin1_General_100_CI_AS") == version.Sha256)))
                orderby version.CreatedAtUtc descending, occurrence.Id
                select new UnreadOriginalReport(
                    occurrence.CaseId,
                    occurrence.Id,
                    version.DocumentId,
                    version.Id,
                    version.FileName,
                    version.MediaType,
                    version.ContentLength,
                    version.Sha256))
            .Take(maximumItems + skipped.Count)
            .ToArrayAsync(cancellationToken);
        return [.. rows.Where(row => !skipped.Contains(row.VersionId)).Take(maximumItems)];
    }

    public Task<bool> RecordAsync(
        UnreadOriginalReport report,
        OriginalReportRead read,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(read);
        return StoreConcurrencyRetry.ExecuteAsync(
            token => RecordOnceAsync(report, read, token), cancellationToken);
    }

    public void Defer(Guid versionId) => deferred.Defer(versionId);

    private async Task<bool> RecordOnceAsync(
        UnreadOriginalReport report,
        OriginalReportRead read,
        CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(db, report.CaseId, cancellationToken);

        // Everything the reading was made on is read again under the lock.
        var occurrence = await EfDocumentCustodyStore.CurrentAuditReports(db, confirmedOnly: true)
            .SingleOrDefaultAsync(
                item => item.CaseId == report.CaseId && item.Id == report.OccurrenceId && item.VersionId == report.VersionId,
                cancellationToken);
        if (occurrence is not { OriginalReportReadState: null or OriginalReportReadState.AwaitingOcr })
        {
            return false;
        }

        // The Case's first report has its details in the Case's own cells,
        // which this never writes.
        var caseEntity = await db.Cases.SingleAsync(item => item.Id == report.CaseId, cancellationToken);
        var first = await OriginalReportValueStore.FirstAsync(db, caseEntity, cancellationToken);
        await OriginalReportValueStore.RecordReadAsync(
            db,
            occurrence,
            read.ForBytes(report.Sha256),
            withDetails: first?.OccurrenceId != occurrence.Id,
            timeProvider.GetUtcNow(),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
