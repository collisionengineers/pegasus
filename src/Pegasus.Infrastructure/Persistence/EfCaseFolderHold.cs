using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Custody;
using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>The Case's durable filing hold and its single leased Box recheck.</summary>
public sealed partial class EfCaseFolderHold(
    IDbContextFactory<PegasusDbContext> dbContextFactory,
    Func<ICaseCustody> custodyFactory,
    TimeProvider timeProvider,
    ILogger<EfCaseFolderHold> logger,
    ICaseFolderHoldSignal? signal = null) : IProcessCaseFolderHold
{
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromMinutes(10);
    internal static readonly DateTimeOffset ParkedUntil = DateTimeOffset.MaxValue;
    private static readonly TimeSpan ProofTimeout = TimeSpan.FromSeconds(15);

    internal static IQueryable<ExternalWorkItemEntity> Active(PegasusDbContext db) =>
        db.ExternalWorkItems.Where(item => item.Kind == ExternalWorkKinds.CaseFolderHold
            && item.State != "completed");

    internal async Task<bool> IsHeldAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await Active(db).AnyAsync(item => item.WorkId == caseId, cancellationToken);
    }

    /// <summary>Re-emits active durable holds independently of the Box recheck.</summary>
    public async Task PublishActiveAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var caseIds = await Active(db).AsNoTracking().Where(item => item.WorkId != null)
            .Select(item => item.WorkId!.Value).ToListAsync(cancellationToken);
        foreach (var caseId in caseIds) PublishActive(caseId);
    }

    /// <summary>Checks a hold and proves the recorded root before a filing effect.</summary>
    internal async Task<bool> MayFileAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        if (await Active(db).AnyAsync(item => item.WorkId == caseId, cancellationToken)) return false;
        var owner = await db.Cases.AsNoTracking().Where(item => item.Id == caseId)
            .Select(item => new { item.Id, item.Reference, item.CustodyRootRemoteId })
            .SingleOrDefaultAsync(cancellationToken);
        if (owner is null || string.IsNullOrWhiteSpace(owner.CustodyRootRemoteId)) return true;
        try
        {
            await custodyFactory().GetExistingCaseRootAsync(owner.Id, owner.Reference, owner.CustodyRootRemoteId, cancellationToken);
        }
        catch (CaseFolderMissingException exception) when (
            string.Equals(exception.FolderId, owner.CustodyRootRemoteId, StringComparison.Ordinal))
        {
            return !await HoldAsync(owner.Id, exception.FolderId, cancellationToken);
        }
        return !await IsHeldAsync(caseId, cancellationToken);
    }

    /// <summary>Creates or rearms one row only if the failed proof names the recorded Case root.</summary>
    internal async Task<bool> HoldAsync(Guid caseId, string folderId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        // This lock is independent of the caller's Case/workflow/document locks.
        // Read-committed snapshot reads the committed Case without waiting for a
        // caller holding its row; the hold uses WorkId, so it takes no Case FK lock.
        await db.Database.AcquireExclusiveAppLockAsync(transaction, $"case-folder-hold:{caseId:N}",
            "The Case folder hold could not be locked.", cancellationToken);
        var owner = await db.Cases.AsNoTracking().SingleOrDefaultAsync(item => item.Id == caseId, cancellationToken);
        if (owner is null || !string.Equals(owner.CustodyRootRemoteId, folderId, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(cancellationToken);
            return false;
        }
        var key = $"case-folder-hold:{caseId:N}";
        var work = await db.ExternalWorkItems.SingleOrDefaultAsync(item => item.OperationKey == key, cancellationToken);
        if (work is null)
        {
            work = new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(), WorkId = caseId, Kind = ExternalWorkKinds.CaseFolderHold,
                OperationKey = key, State = "pending", DueAtUtc = timeProvider.GetUtcNow() + RecheckInterval,
                ExternalReceipt = folderId
            };
            db.ExternalWorkItems.Add(work);
        }
        else if (work.State is "completed" or "processing")
        {
            // A newer negative proof invalidates a recheck already in flight;
            // its lease can no longer complete this hold on an older proof.
            work.State = "pending";
            work.DueAtUtc = timeProvider.GetUtcNow() + RecheckInterval;
            work.ExternalReceipt = folderId;
            work.CompletedAtUtc = null;
            work.LeaseToken = null;
            work.LeaseExpiresAtUtc = null;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        PublishActive(caseId);
        return true;
    }

    public async Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken)
    {
        var token = Guid.NewGuid().ToString("N");
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var claimed = await db.ExternalWorkItems
            .Where(item => item.Id == workItemId && item.Kind == ExternalWorkKinds.CaseFolderHold
                && ((item.State == "pending" && item.DueAtUtc <= now) || item.State == "dispatching" || item.State == "queued"
                    || (item.State == "processing" && item.LeaseExpiresAtUtc <= now)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, "processing")
                .SetProperty(item => item.LeaseToken, token)
                .SetProperty(item => item.LeaseExpiresAtUtc, now + RecheckInterval), cancellationToken);
        if (claimed == 0) return;
        var work = await db.ExternalWorkItems.AsNoTracking().SingleAsync(item => item.Id == workItemId, cancellationToken);
        var owner = work.WorkId is { } caseId
            ? await db.Cases.AsNoTracking().SingleOrDefaultAsync(item => item.Id == caseId, cancellationToken)
            : null;
        var restored = false;
        if (owner is not null && !string.IsNullOrWhiteSpace(work.ExternalReceipt)
            && string.Equals(owner.CustodyRootRemoteId, work.ExternalReceipt, StringComparison.Ordinal))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProofTimeout);
            try
            {
                await custodyFactory().GetExistingCaseRootAsync(owner.Id, owner.Reference, work.ExternalReceipt, timeout.Token);
                restored = true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // A negative or inconclusive Box proof keeps the same durable hold.
                LogRecheckFailure(logger, owner.Id, exception.GetType().Name);
            }
        }
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        if (owner is not null)
        {
            await db.Database.AcquireExclusiveAppLockAsync(transaction, $"case-folder-hold:{owner.Id:N}",
                "The Case folder hold could not be locked.", cancellationToken);
            if (restored)
            {
                var currentRoot = await db.Cases.AsNoTracking().Where(item => item.Id == owner.Id)
                    .Select(item => item.CustodyRootRemoteId).SingleAsync(cancellationToken);
                restored = string.Equals(currentRoot, work.ExternalReceipt, StringComparison.Ordinal);
            }
        }
        var changed = await db.ExternalWorkItems.Where(item => item.Id == workItemId
                && item.State == "processing" && item.LeaseToken == token)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, restored ? "completed" : "pending")
                .SetProperty(item => item.DueAtUtc, timeProvider.GetUtcNow() + RecheckInterval)
                .SetProperty(item => item.CompletedAtUtc, restored ? timeProvider.GetUtcNow() : (DateTimeOffset?)null)
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null), cancellationToken);
        if (changed != 0 && restored && owner is not null)
        {
            await db.ExternalWorkItems.Where(item => (item.CaseId == owner.Id || item.SourceCaseId == owner.Id)
                    && item.DueAtUtc == ParkedUntil && item.State == "pending"
                    && item.Kind != ExternalWorkKinds.CaseFolderHold
                    && !db.ExternalWorkItems.Any(hold => hold.Kind == ExternalWorkKinds.CaseFolderHold
                        && hold.State != "completed" && (hold.WorkId == item.CaseId || hold.WorkId == item.SourceCaseId)))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.DueAtUtc, timeProvider.GetUtcNow()), cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (changed != 0 && !restored && owner is not null) PublishActive(owner.Id);
    }

    private void PublishActive(Guid caseId)
    {
        LogActiveHold(logger, caseId);
        try { signal?.Active(caseId); }
        catch (Exception exception) { LogSignalFailure(logger, caseId, exception.GetType().Name); }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Case folder alert signal for {CaseId} could not be published ({ErrorType}).")]
    private static partial void LogSignalFailure(ILogger logger, Guid caseId, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "CaseFolderHoldActive {CaseId}")]
    private static partial void LogActiveHold(ILogger logger, Guid caseId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Case folder proof for {CaseId} was inconclusive or still missing ({ErrorType}).")]
    private static partial void LogRecheckFailure(ILogger logger, Guid caseId, string errorType);
}
