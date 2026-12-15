using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class CheckScheduledMail(
    IDbContextFactory<PegasusDbContext> factory,
    IScheduledMailStore schedules,
    ISentEvidenceCheckLeaseStore leases,
    IApprovedSentCheckSource source,
    PollSentEvidence poll,
    TimeProvider clock) : ICheckScheduledMail
{
    private static readonly ActionActor Worker = ActionActor.SystemWorker("scheduled-sent-check");

    public async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        var claim = await ClaimAsync(cancellationToken);
        if (claim is null) return;
        ApprovedSentPollLease? lease = null;
        var settle = false;
        var defer = false;
        var retryAfter = TimeSpan.Zero;
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var observed = await db.Set<StaffMailSendOperationEntity>().AsNoTracking().SingleOrDefaultAsync(operation =>
                operation.ActorSubjectId == claim.Actor && operation.MailboxId == claim.MailboxId
                && operation.OperationKey == claim.Key, cancellationToken);
            if (observed is null)
            {
                settle = true;
                return;
            }
            IAsyncDisposable execution;
            try { execution = await new SqlStaffMailExecutionLock(factory).AcquireAsync(observed.Id, cancellationToken); }
            catch (InvalidOperationException) { defer = true; return; }
            DateTimeOffset started;
            await using (execution)
            {
                if (!await CurrentAsync(claim, observed, false, cancellationToken)) return;
                if (observed.State is StaffMailState.Prepared or StaffMailState.DraftCreating or StaffMailState.DraftReady
                    or StaffMailState.Failed or StaffMailState.Cancelled or StaffMailState.Submitted or StaffMailState.Sent
                    || observed.State == StaffMailState.Unknown && ScheduledMailRecovery.ProvedPreSend(
                        observed.AttemptStage, observed.DraftImmutableId, observed.SubmittedAtUtc))
                {
                    settle = true;
                    return;
                }
                if (observed.State is not (StaffMailState.Sending or StaffMailState.Unknown)) return;
                if (!await CurrentAsync(claim, observed, true, cancellationToken)) return;
                var aggregate = observed.Id.ToString("D");
                started = await db.ActionHistory.AsNoTracking().Where(history => history.AggregateType == "StaffMailSend"
                    && history.AggregateId == aggregate && history.EventKind == "staff-mail-sending")
                    .OrderByDescending(history => history.OccurredAtUtc).Select(history => (DateTimeOffset?)history.OccurredAtUtc)
                    .FirstOrDefaultAsync(cancellationToken) ?? observed.RequestedAtUtc;
            }
            lease = await leases.ClaimForCheckAsync(claim.MailboxId, clock.GetUtcNow(), TimeSpan.FromMinutes(1), cancellationToken);
            if (lease is null) { defer = true; return; }
            if (lease.Generation != observed.MailboxGeneration) return;
            var from = started.AddMinutes(-2) > lease.StartBoundaryUtc ? started.AddMinutes(-2) : lease.StartBoundaryUtc;
            var now = clock.GetUtcNow();
            var to = started.AddMinutes(15) < now ? started.AddMinutes(15) : now;
            if (from > to) return;
            var item = await source.FindExactAsync(lease, observed.Id, from, to, cancellationToken);
            if (item is null) return;
            try { execution = await new SqlStaffMailExecutionLock(factory).AcquireAsync(observed.Id, cancellationToken); }
            catch (InvalidOperationException) { defer = true; return; }
            await using (execution)
            {
                if (!await CurrentAsync(claim, observed, true, cancellationToken, lease)) return;
                await poll.ObserveCheckAsync(lease, item, observed.Id, Worker, cancellationToken);
                settle = true;
            }
        }
        catch (ApprovedSentSourceThrottledException exception)
        {
            retryAfter = exception.RetryAfter;
            defer = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            defer = true;
            throw;
        }
        finally
        {
            try
            {
                if (lease is not null) await leases.ReleaseCheckAsync(lease, CancellationToken.None);
            }
            finally
            {
                try
                {
                    if (settle) await schedules.FinishAsync(claim.Id, claim.Version, ScheduledMailState.Unknown,
                        null, [], CancellationToken.None);
                }
                finally { await CompleteAsync(claim, retryAfter, defer, CancellationToken.None); }
            }
        }
    }

    private sealed record Claim(Guid Id, long Version, string Actor, Guid MailboxId, string Key);

    private async Task<Claim?> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var now = clock.GetUtcNow();
        var row = await db.Set<ScheduledMailEntity>().Where(item => item.State == ScheduledMailState.Unknown
            && item.CheckRequestedUtc != null && (item.CheckNotBeforeUtc == null || item.CheckNotBeforeUtc <= now))
            .OrderBy(item => item.CheckRequestedUtc).ThenBy(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        if (row is null) return null;
        row.Version = checked(row.Version + 1);
        row.CheckNotBeforeUtc = now.AddMinutes(1);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(row.Id, row.Version, row.ActorSubjectId, row.MailboxId, row.OperationKey);
    }

    private async Task<bool> CurrentAsync(Claim claim, StaffMailSendOperationEntity observed, bool requireActiveMailbox,
        CancellationToken cancellationToken, ApprovedSentPollLease? lease = null)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var current = await db.Set<ScheduledMailEntity>().AnyAsync(item => item.Id == claim.Id && item.Version == claim.Version
            && item.State == ScheduledMailState.Unknown && item.ActorSubjectId == claim.Actor && item.MailboxId == claim.MailboxId
            && item.OperationKey == claim.Key, cancellationToken)
            && await db.Set<StaffMailSendOperationEntity>().AnyAsync(item => item.Id == observed.Id && item.Version == observed.Version
                && item.ActorSubjectId == claim.Actor && item.MailboxId == claim.MailboxId && item.OperationKey == claim.Key
                && item.MailboxGeneration == observed.MailboxGeneration, cancellationToken)
            && (!requireActiveMailbox || await db.ApprovedMailboxes.AnyAsync(item => item.Id == claim.MailboxId && item.AllowOutgoing
                && item.MailboxGeneration == observed.MailboxGeneration, cancellationToken));
        if (!current || lease is null) return current;
        var now = clock.GetUtcNow();
        return await db.ApprovedMailboxes.AnyAsync(item => item.Id == claim.MailboxId && item.AllowOutgoing
                && item.MailboxGeneration == lease.Generation && item.MailboxIdentity == lease.MailboxId
                && item.SentFolderIdentity == lease.SentFolderIdentity, cancellationToken)
            && await db.ApprovedSentPollStates.AnyAsync(item => item.MailboxId == lease.MailboxId
                && item.LeaseToken == lease.LeaseToken && item.Generation == lease.Generation
                && item.LeaseExpiresAtUtc > now
                && item.SentFolderIdentity == lease.SentFolderIdentity && item.StartBoundaryUtc == lease.StartBoundaryUtc, cancellationToken);
    }

    private async Task CompleteAsync(Claim claim, TimeSpan retryAfter, bool defer, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginReadCommittedAsync(cancellationToken);
        await EfStaffMailSendStore.AcquireTransactionLockAsync(db, transaction, "staff-mail-prepare", cancellationToken);
        var row = await db.Set<ScheduledMailEntity>().SingleOrDefaultAsync(item => item.Id == claim.Id
            && item.Version == claim.Version && item.State == ScheduledMailState.Unknown, cancellationToken);
        if (row is null) return;
        if (!defer) row.CheckRequestedUtc = null;
        if (retryAfter > TimeSpan.Zero && clock.GetUtcNow().Add(retryAfter) > row.CheckNotBeforeUtc)
            row.CheckNotBeforeUtc = clock.GetUtcNow().Add(retryAfter);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
