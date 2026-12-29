using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfIntakeWorkStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IIntakeWorkStore, IStagedArtifactAuthority
{
    public async Task<IntakeStagedReceipt?> FindBySourceIdentityAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        var channel = EfIntakeReceiptStore.ToCode(sourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.IntakeStagedReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channel
                    && item.ExternalReceiptToken == sourceIdentity.ExternalReceiptToken,
                cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<StagedArtifactAuthority?> FindAsync(
        string storageKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var staged = await context.IntakeStagedReceipts
            .AsNoTracking()
            .Include(item => item.WorkItem)
            .SingleOrDefaultAsync(
                item => item.StorageKey == storageKey,
                cancellationToken);
        if (staged is null)
        {
            return null;
        }

        var state = StagedArtifactAuthorityState.Unmatched;
        if (staged.WorkItem is { } workItem)
        {
            state = workItem.State switch
            {
                "failed" => StagedArtifactAuthorityState.Failed,
                "completed" => await HasDurablyRetainedSourceAsync(
                    context,
                    workItem,
                    staged,
                    cancellationToken)
                    ? StagedArtifactAuthorityState.Completed
                    : StagedArtifactAuthorityState.CompletedSourceNotRetained,
                "pending" or "dispatching" or "dispatched" or "processing" or "retry_scheduled"
                    => StagedArtifactAuthorityState.Pending,
                _ => StagedArtifactAuthorityState.Unmatched
            };
        }

        return new(
            staged.StorageKey,
            staged.SourceHash,
            staged.SourceLength,
            state);
    }

    private static async Task<bool> HasDurablyRetainedSourceAsync(
        PegasusDbContext context,
        IntakeWorkItemEntity workItem,
        IntakeStagedReceiptEntity staged,
        CancellationToken cancellationToken)
    {
        if (workItem.ProcessedReceiptId is not { } receiptId)
        {
            return false;
        }

        return await context.IntakeAssets
            .AsNoTracking()
            .AnyAsync(
                asset => asset.IntakeReceiptId == receiptId
                    && asset.Kind == "source"
                    && asset.ContentHash == staged.SourceHash
                    && asset.ContentLength == staged.SourceLength
                    && asset.StorageKey != staged.StorageKey,
                cancellationToken);
    }

    public Task<ReceivedIntake> ReceiveAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken) =>
        ReceiveWithRetryAsync(receipt, operationKey, cancellationToken);

    private Task<ReceivedIntake> ReceiveWithRetryAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => ReceiveCoreAsync(receipt, operationKey, token),
            cancellationToken,
            exception => exception is TimeoutException || StoreConcurrencyRetry.IsDeadlockOrKeyCollision(exception));

    private async Task<ReceivedIntake> ReceiveCoreAsync(
        IntakeStagedReceipt receipt,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var channel = EfIntakeReceiptStore.ToCode(receipt.SourceIdentity.Channel);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (receipt.ExpectedSubmissionGroupId is { } expectedGroup && receipt.ExpectedSubmissionToken is { } submissionToken)
        {
            await context.Database.AcquireExclusiveAppLockAsync(transaction, "whatsapp-burst-submission:" + submissionToken,
                "Could not acquire the WhatsApp submission lock.", cancellationToken);
            var valid = receipt.SourceIdentity.Channel == IntakeSourceChannel.WhatsApp
                && await context.IntakeSubmissionGroups.AnyAsync(group => group.Id == expectedGroup
                    && group.SourceChannel == channel && group.SubmissionToken == submissionToken
                    && group.DiscardedAtUtc == null, cancellationToken);
            if (!valid) throw new IntakeSubmissionGroupSupersededException();
        }
        else if (receipt.ExpectedSubmissionGroupId is not null || receipt.ExpectedSubmissionToken is not null)
        {
            throw new IntakeSubmissionGroupSupersededException();
        }

        var existing = await context.IntakeStagedReceipts
            .Include(item => item.WorkItem)
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channel
                    && item.ExternalReceiptToken == receipt.SourceIdentity.ExternalReceiptToken,
                cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.SourceHash, receipt.SourceHash, StringComparison.Ordinal))
            {
                throw new IntakeSourceIdentityConflictException(
                    existing.SourceHash,
                    receipt.SourceHash);
            }

            if (existing.WorkItem is null)
            {
                throw new InvalidDataException(
                    "The staged intake receipt does not have a durable work item.");
            }

            return new(existing.Id, true);
        }

        var entity = new IntakeStagedReceiptEntity
        {
            Id = receipt.Id,
            SourceFileName = receipt.SourceFileName,
            MediaType = receipt.MediaType,
            SourceLength = receipt.SourceLength,
            SourceHash = receipt.SourceHash,
            SourceChannel = channel,
            ExternalReceiptToken = receipt.SourceIdentity.ExternalReceiptToken,
            ReceivedAtUtc = receipt.ReceivedAtUtc,
            Actor = receipt.Actor,
            StorageKey = receipt.StorageKey,
            StagedAtUtc = receipt.StagedAtUtc,
            DeclaredCaseId = receipt.DeclaredCaseId,
            DeclaredDocumentType = receipt.DeclaredDocumentType?.ToString()
        };
        context.IntakeStagedReceipts.Add(entity);
        context.IntakeWorkItems.Add(new()
        {
            Id = Guid.NewGuid(),
            StagedReceipt = entity,
            StagedReceiptId = entity.Id,
            OperationKey = operationKey,
            State = ToCode(IntakeWorkState.Pending),
            AttemptCount = 0,
            DueAtUtc = receipt.StagedAtUtc
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(entity.Id, false);
    }

    public async Task<IntakeWorkItem?> ClaimDispatchAsync(
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (await FindNextDispatchCandidateAsync(context, nowUtc, cancellationToken) is not { } candidateId)
        {
            return null;
        }

        // A claim that lost the item to a concurrent one waits on its lock,
        // then finds it no longer pending, and the tick ends at that null.
        var item = await Locked(context, candidateId).SingleOrDefaultAsync(
            item => (item.State == "pending" || item.State == "retry_scheduled")
                && item.FailureCode != HoldingFolderNotFoundException.FailureCode,
            cancellationToken);
        if (item is null || item.DueAtUtc > nowUtc)
        {
            return null;
        }

        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        item.State = ToCode(IntakeWorkState.Dispatching);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(item);
    }

    public async Task<IntakeWorkItem?> ClaimDispatchAsync(
        Guid stagedReceiptId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (stagedReceiptId == Guid.Empty)
        {
            throw new ArgumentException("A staged receipt identifier is required.", nameof(stagedReceiptId));
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await LockedForReceipt(context, stagedReceiptId).SingleOrDefaultAsync(
            candidate => (candidate.State == "pending" || candidate.State == "retry_scheduled")
                && candidate.FailureCode != HoldingFolderNotFoundException.FailureCode
                && candidate.DueAtUtc <= nowUtc,
            cancellationToken);
        if (item is null)
        {
            return null;
        }

        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        item.State = ToCode(IntakeWorkState.Dispatching);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(item);
    }

    public Task MarkDispatchedAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        UpdateDispatchClaimIfOwnedAsync(
            workItemId,
            leaseToken,
            IntakeWorkState.Dispatched,
            nowUtc,
            clearFailure: true,
            cancellationToken);

    public Task ReleaseDispatchAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken) =>
        UpdateDispatchClaimIfOwnedAsync(
            workItemId,
            leaseToken,
            IntakeWorkState.Pending,
            dueAtUtc,
            clearFailure: false,
            cancellationToken);

    public async Task<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?> ClaimProcessingAsync(
        Guid stagedReceiptId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Read before the work row is locked, as a link locks its association
        // before the work row. A link committing after this read is treated as
        // new by the settlement, which only costs a prompt extra pass.
        var observedLinkStamp = await ObservedLinkStampAsync(
            context, stagedReceiptId, cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await LockedForReceipt(context, stagedReceiptId)
            .Include(item => item.StagedReceipt)
            .SingleOrDefaultAsync(cancellationToken);
        if (item is null || item.State is "completed" or "failed")
        {
            return null;
        }

        if (item.State == "processing" && item.LeaseExpiresAtUtc > nowUtc)
        {
            return null;
        }

        if (item.State is not ("dispatching" or "dispatched" or "processing"))
        {
            return null;
        }

        item.State = ToCode(IntakeWorkState.Processing);
        item.AttemptCount++;
        item.LeaseToken = Guid.NewGuid().ToString("N");
        item.LeaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var mapped = Map(item);
        if (item.ProcessedReceiptId is { } receiptId
            && await context.IntakeReceipts.AnyAsync(receipt => receipt.Id == receiptId
                && receipt.FailureCode == EfIntakeReceiptStore.ReevaluationPendingCode, cancellationToken))
        {
            mapped = mapped with { IsReevaluation = true, HasPendingEvaluation = false };
        }
        mapped = mapped with { ObservedLinkStamp = observedLinkStamp };
        return (mapped, Map(item.StagedReceipt));
    }

    public async Task<IntakeEvaluationRevision> RecordEvaluationAsync(
        Guid workItemId,
        string leaseToken,
        Guid processedReceiptId,
        DateTimeOffset completedAtUtc,
        bool isReevaluation,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var item = await Locked(context, workItemId).SingleOrDefaultAsync(
            item => item.LeaseToken == leaseToken,
            cancellationToken)
            ?? throw new InvalidOperationException("The intake work item lease was lost before completion.");
        var stagedReceiptId = item.StagedReceiptId;
        if (!isReevaluation && item.ProcessedReceiptId is not null && item.CompletedAtUtc is null)
        {
            // None is on record where the pass that stored the receipt stopped
            // before recording its evaluation: this one is then the first.
            var pending = await context.IntakeEvaluations
                .Where(candidate => candidate.StagedReceiptId == stagedReceiptId
                    && candidate.ProcessedReceiptId == processedReceiptId)
                .OrderByDescending(candidate => candidate.Revision)
                .FirstOrDefaultAsync(cancellationToken);
            if (pending is not null)
            {
                return Map(pending);
            }
        }
        var revision = (await context.IntakeEvaluations
            .Where(evaluation => evaluation.StagedReceiptId == stagedReceiptId)
            .Select(evaluation => (int?)evaluation.Revision)
            .MaxAsync(cancellationToken) ?? 0) + 1;
        var evaluation = new IntakeEvaluationEntity
        {
            Id = Guid.NewGuid(),
            StagedReceiptId = item.StagedReceiptId,
            ProcessedReceiptId = processedReceiptId,
            Revision = revision,
            EvaluatedAtUtc = completedAtUtc
        };
        context.IntakeEvaluations.Add(evaluation);
        item.ProcessedReceiptId = processedReceiptId;
        item.CompletedAtUtc = null;
        item.FailureCode = null;
        // A photo link's item learns its receipt here, under the work item's
        // lock, so its capture can settle without a second sweep.
        await EfPhotoCaptureItemProcessing.RecordIfPhotoCaptureAsync(
            context, stagedReceiptId, processedReceiptId, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(evaluation);
    }

    public Task CompleteProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken) =>
        UpdateClaimedAsync(workItemId, leaseToken, item =>
        {
            if (item.ProcessedReceiptId is null)
            {
                throw new InvalidOperationException("Intake cannot complete before its evaluation is recorded.");
            }

            item.State = ToCode(IntakeWorkState.Completed);
            item.CompletedAtUtc = completedAtUtc;
            item.LeaseToken = null;
            item.LeaseExpiresAtUtc = null;
            item.FailureCode = null;
        }, cancellationToken);

    public async Task<IntakeEvaluationRevision?> GetCompletedEvaluationAsync(
        Guid stagedReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var item = await context.IntakeWorkItems
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.StagedReceiptId == stagedReceiptId && item.State == "completed",
                cancellationToken);
        if (item is null)
        {
            return null;
        }

        if (item.ProcessedReceiptId is not { } processedReceiptId)
        {
            throw new InvalidDataException(
                "The completed intake work item does not identify its processed receipt.");
        }

        var evaluation = await context.IntakeEvaluations
            .AsNoTracking()
            .Where(candidate => candidate.StagedReceiptId == stagedReceiptId
                && candidate.ProcessedReceiptId == processedReceiptId)
            .OrderByDescending(candidate => candidate.Revision)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidDataException(
                "The completed intake work item does not have an evaluation revision.");
        return Map(evaluation);
    }

    public Task RetryProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        CancellationToken cancellationToken) =>
        SettleRetryAsync(
            workItemId, leaseToken, dueAtUtc, failureCode, terminal,
            compareLink: false, observedLinkStamp: 0, nowUtc: dueAtUtc, cancellationToken: cancellationToken);

    public Task RetryProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        long observedLinkStamp,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        SettleRetryAsync(
            workItemId, leaseToken, dueAtUtc, failureCode, terminal,
            compareLink: true, observedLinkStamp, nowUtc, cancellationToken: cancellationToken);

    public Task ParkProcessingAsync(
        Guid workItemId,
        string leaseToken,
        long observedLinkStamp,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        SettleRetryAsync(
            workItemId,
            leaseToken,
            nowUtc,
            HoldingFolderNotFoundException.FailureCode,
            terminal: false,
            compareLink: true,
            observedLinkStamp,
            nowUtc,
            parkWhenUnlinked: true,
            cancellationToken: cancellationToken);

    public async Task<bool> HasHoldingFolderWaitsAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IntakeWorkItems
            .AsNoTracking()
            .AnyAsync(item => item.State == "retry_scheduled"
                && item.FailureCode == HoldingFolderNotFoundException.FailureCode,
                cancellationToken);
    }

    public async Task<int> ResumeHoldingFolderWaitsAsync(
        int maximumItems,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (maximumItems <= 0)
        {
            return 0;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workItemIds = await context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => item.State == "retry_scheduled"
                && item.FailureCode == HoldingFolderNotFoundException.FailureCode)
            .OrderBy(item => item.DueAtUtc)
            .ThenBy(item => item.Id)
            .Take(maximumItems)
            .Select(item => item.Id)
            .ToArrayAsync(cancellationToken);
        if (workItemIds.Length == 0)
        {
            return 0;
        }

        return await context.IntakeWorkItems
            .Where(item => workItemIds.Contains(item.Id)
                && item.State == "retry_scheduled"
                && item.FailureCode == HoldingFolderNotFoundException.FailureCode)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.DueAtUtc, nowUtc)
                .SetProperty(item => item.FailureCode, (string?)null),
                cancellationToken);
    }

    /// <summary>
    /// Settles a lease-owned retry. A scheduled retry is due now instead of at
    /// its backoff when the receipt holds a staff or agent link the attempt had
    /// not observed when it claimed the work. Present receipts use the
    /// association-before-work lock order; a missing receipt is serialized by
    /// its source-pair range lock before the work row is acquired.
    /// </summary>
    private async Task SettleRetryAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        bool compareLink,
        long observedLinkStamp,
        DateTimeOffset nowUtc,
        bool parkWhenUnlinked = false,
        CancellationToken cancellationToken = default)
    {
        if (!compareLink || terminal)
        {
            await SettleWithoutLinkComparisonAsync(
                workItemId, leaseToken, dueAtUtc, failureCode, terminal, cancellationToken);
            return;
        }

        // A receipt can be created after the worker has failed but before it
        // releases its lease. Serialize that absent-identity case with the
        // creator's existing source-pair range lock. If the receipt is already
        // present, release this probe transaction before taking association or
        // work locks, then settle against the verified receipt in a new one.
        while (await SettleWithLinkComparisonAsync(
            workItemId,
            leaseToken,
            dueAtUtc,
            failureCode,
            observedLinkStamp,
            nowUtc,
            parkWhenUnlinked,
            cancellationToken))
        {
            // The same lease's processed-receipt binding changed between its
            // initial read and work-row lock. Restart with the current binding.
        }
    }

    private async Task SettleWithoutLinkComparisonAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        if (terminal)
        {
            var stageId = await context.IntakeWorkItems.Where(work => work.Id == workItemId)
                .Select(work => work.StagedReceiptId).SingleAsync(cancellationToken);
            await ReleaseAbandonedAsync(context, stageId, dueAtUtc, cancellationToken);
        }
        var item = await Locked(context, workItemId).SingleOrDefaultAsync(
            candidate => candidate.LeaseToken == leaseToken,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "The intake work item lease was lost before its state could be persisted.");
        ApplyRetrySettlement(item, dueAtUtc, failureCode, terminal);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <returns>True when the same lease's receipt binding changed and must be re-read.</returns>
    private async Task<bool> SettleWithLinkComparisonAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        string failureCode,
        long observedLinkStamp,
        DateTimeOffset nowUtc,
        bool parkWhenUnlinked,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var identity = await ReadSettlementIdentityAsync(context, workItemId, leaseToken, cancellationToken)
            ?? throw new InvalidOperationException(
                "The intake work item lease was lost before its state could be persisted.");

        if (identity.ProcessedReceiptId is { } processedReceiptId)
        {
            var boundReceiptId = await BoundReceiptIdAsync(
                context,
                processedReceiptId,
                identity.SourceChannel,
                identity.ExternalReceiptToken,
                identity.SourceHash,
                cancellationToken);
            var current = boundReceiptId is null
                ? 0
                : await LinkStampAsync(
                    context,
                    processedReceiptId,
                    identity.SourceChannel,
                    identity.ExternalReceiptToken,
                    identity.SourceHash,
                    lockAssociation: true,
                    cancellationToken);
            var item = await LockSettlementWorkAsync(context, workItemId, leaseToken, cancellationToken);
            if (!SameBinding(item, identity))
            {
                return true;
            }

            if (parkWhenUnlinked)
            {
                ApplyParkSettlement(item, failureCode, current != 0 && current != observedLinkStamp, nowUtc);
            }
            else
            {
                ApplyRetrySettlement(
                    item,
                    dueAtUtc,
                    failureCode,
                    terminal: false,
                    linkedSinceClaim: current != 0 && current != observedLinkStamp,
                    nowUtc: nowUtc);
            }
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        var candidateReceiptId = await ProbeReceiptIdBySourceIdentityAsync(
            context,
            identity.SourceChannel,
            identity.ExternalReceiptToken,
            cancellationToken);
        if (candidateReceiptId is null)
        {
            // Keep the source-pair gap lock through lease verification and
            // ordinary settlement. A creator for this pair must wait, then
            // its committed link will see RetryScheduled and bring it due.
            var item = await LockSettlementWorkAsync(context, workItemId, leaseToken, cancellationToken);
            if (!SameBinding(item, identity))
            {
                return true;
            }

            if (parkWhenUnlinked)
            {
                ApplyParkSettlement(item, failureCode, linkedSinceClaim: false, nowUtc);
            }
            else
            {
                ApplyRetrySettlement(item, dueAtUtc, failureCode, terminal: false);
            }
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return await SettleAgainstProbedReceiptAsync(
            workItemId,
            leaseToken,
            identity,
            candidateReceiptId.Value,
            dueAtUtc,
            failureCode,
            observedLinkStamp,
            nowUtc,
            parkWhenUnlinked,
            cancellationToken);
    }

    private async Task<bool> SettleAgainstProbedReceiptAsync(
        Guid workItemId,
        string leaseToken,
        SettlementIdentity expectedIdentity,
        Guid candidateReceiptId,
        DateTimeOffset dueAtUtc,
        string failureCode,
        long observedLinkStamp,
        DateTimeOffset nowUtc,
        bool parkWhenUnlinked,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var identity = await ReadSettlementIdentityAsync(context, workItemId, leaseToken, cancellationToken)
            ?? throw new InvalidOperationException(
                "The intake work item lease was lost before its state could be persisted.");
        if (!SameBinding(identity, expectedIdentity))
        {
            return true;
        }

        var boundReceiptId = await BoundReceiptIdAsync(
            context,
            candidateReceiptId,
            identity.SourceChannel,
            identity.ExternalReceiptToken,
            identity.SourceHash,
            cancellationToken);
        var current = boundReceiptId is null
            ? 0
            : await LinkStampAsync(
                context,
                candidateReceiptId,
                identity.SourceChannel,
                identity.ExternalReceiptToken,
                identity.SourceHash,
                lockAssociation: true,
                cancellationToken);
        var item = await LockSettlementWorkAsync(context, workItemId, leaseToken, cancellationToken);
        if (!SameBinding(item, identity))
        {
            return true;
        }

        if (parkWhenUnlinked)
        {
            ApplyParkSettlement(item, failureCode, current != 0 && current != observedLinkStamp, nowUtc);
        }
        else
        {
            ApplyRetrySettlement(
                item,
                dueAtUtc,
                failureCode,
                terminal: false,
                linkedSinceClaim: current != 0 && current != observedLinkStamp,
                nowUtc: nowUtc);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return false;
    }

    private static async Task<SettlementIdentity?> ReadSettlementIdentityAsync(
        PegasusDbContext context,
        Guid workItemId,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        var identity = await context.IntakeWorkItems
            .AsNoTracking()
            .Where(candidate => candidate.Id == workItemId
                && candidate.LeaseToken == leaseToken
                && candidate.State == "processing")
            .Select(candidate => new
            {
                candidate.ProcessedReceiptId,
                candidate.StagedReceipt.SourceChannel,
                candidate.StagedReceipt.ExternalReceiptToken,
                candidate.StagedReceipt.SourceHash
            })
            .FirstOrDefaultAsync(cancellationToken);
        return identity is null
            ? null
            : new(identity.ProcessedReceiptId, identity.SourceChannel,
                identity.ExternalReceiptToken, identity.SourceHash);
    }

    private static async Task<IntakeWorkItemEntity> LockSettlementWorkAsync(
        PegasusDbContext context,
        Guid workItemId,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        return await Locked(context, workItemId)
            .Include(candidate => candidate.StagedReceipt)
            .SingleOrDefaultAsync(candidate => candidate.LeaseToken == leaseToken
                && candidate.State == "processing", cancellationToken)
            ?? throw new InvalidOperationException(
                "The intake work item lease was lost before its state could be persisted.");
    }

    private static bool SameBinding(IntakeWorkItemEntity item, SettlementIdentity identity) =>
        item.ProcessedReceiptId == identity.ProcessedReceiptId
        && item.StagedReceipt.SourceChannel == identity.SourceChannel
        && item.StagedReceipt.ExternalReceiptToken == identity.ExternalReceiptToken
        && item.StagedReceipt.SourceHash == identity.SourceHash;

    private static bool SameBinding(SettlementIdentity current, SettlementIdentity expected) =>
        current.ProcessedReceiptId == expected.ProcessedReceiptId
        && current.SourceChannel == expected.SourceChannel
        && current.ExternalReceiptToken == expected.ExternalReceiptToken
        && current.SourceHash == expected.SourceHash;

    private static async Task<Guid?> ProbeReceiptIdBySourceIdentityAsync(
        PegasusDbContext context,
        string sourceChannel,
        string externalReceiptToken,
        CancellationToken cancellationToken) =>
        await context.Database.SqlQuery<Guid>(
                $"""
                SELECT [Id] AS [Value]
                FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK, INDEX([IX_IntakeReceipts_SourceChannel_ExternalReceiptToken]), FORCESEEK)
                WHERE [SourceChannel] = {sourceChannel}
                  AND [ExternalReceiptToken] = {externalReceiptToken}
                """)
            .Select(id => (Guid?)id)
            .FirstOrDefaultAsync(cancellationToken);

    private static void ApplyRetrySettlement(
        IntakeWorkItemEntity item,
        DateTimeOffset dueAtUtc,
        string failureCode,
        bool terminal,
        bool linkedSinceClaim = false,
        DateTimeOffset? nowUtc = null)
    {
        item.State = ToCode(terminal ? IntakeWorkState.Failed : IntakeWorkState.RetryScheduled);
        item.DueAtUtc = linkedSinceClaim && nowUtc is { } now && now < dueAtUtc ? now : dueAtUtc;
        item.FailureCode = failureCode;
        item.LeaseToken = null;
        item.LeaseExpiresAtUtc = null;
    }

    private static void ApplyParkSettlement(
        IntakeWorkItemEntity item,
        string failureCode,
        bool linkedSinceClaim,
        DateTimeOffset nowUtc)
    {
        if (item.AttemptCount <= 0)
        {
            throw new InvalidDataException("A claimed intake work item has no attempt to return.");
        }

        item.AttemptCount--;
        item.State = ToCode(IntakeWorkState.RetryScheduled);
        if (linkedSinceClaim)
        {
            item.DueAtUtc = nowUtc;
            item.FailureCode = null;
        }
        else
        {
            item.FailureCode = failureCode;
        }
        item.LeaseToken = null;
        item.LeaseExpiresAtUtc = null;
    }

    public async Task MarkPoisonedAsync(
        Guid stagedReceiptId,
        DateTimeOffset failedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // Probe and lock the destination before changing the work row.
        // Losing the conditional update rolls back the whole release.
        await ReleaseAbandonedAsync(context, stagedReceiptId, failedAtUtc, cancellationToken);
        var changed = await context.IntakeWorkItems
            .Where(item => item.StagedReceiptId == stagedReceiptId
                && item.State != "completed"
                && item.State != "failed"
                && (item.State != "retry_scheduled"
                    || item.FailureCode == null
                    || item.FailureCode != "holding_folder_missing"))
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, ToCode(IntakeWorkState.Failed))
                .SetProperty(item => item.DueAtUtc, failedAtUtc)
                .SetProperty(item => item.FailureCode, "queue_poisoned")
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null), cancellationToken);
        if (changed == 0 && !await context.IntakeWorkItems.AsNoTracking()
                .AnyAsync(item => item.StagedReceiptId == stagedReceiptId, cancellationToken))
        {
            throw new InvalidDataException("The poisoned intake work message does not identify a staged receipt.");
        }
        if (changed == 0)
        {
            return;
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<int> RecoverInterruptedWorkAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleDispatchedBeforeUtc,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        if (maximumItems <= 0)
        {
            return 0;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await FindRecoveryCandidatesAsync(
            context,
            nowUtc,
            staleDispatchedBeforeUtc,
            maximumItems,
            cancellationToken);
        var recovered = 0;
        foreach (var candidate in candidates)
        {
            var terminal = candidate.State == "processing" && candidate.AttemptCount >= 5;
            var targetState = candidate.State switch
            {
                "dispatching" => ToCode(IntakeWorkState.Pending),
                "dispatched" => ToCode(IntakeWorkState.Pending),
                "processing" when terminal => ToCode(IntakeWorkState.Failed),
                "processing" => ToCode(IntakeWorkState.RetryScheduled),
                _ => throw new InvalidDataException(
                    $"Unknown recoverable intake work state '{candidate.State}'.")
            };
            var failureCode = terminal ? "processing_lease_expired" : null;
            await using var transaction = terminal
                ? await context.Database.BeginReadCommittedAsync(cancellationToken)
                : null;
            if (terminal)
            {
                await ReleaseAbandonedAsync(context, candidate.StagedReceiptId, nowUtc, cancellationToken);
            }
            var changed = await context.IntakeWorkItems
                .Where(item => item.Id == candidate.Id
                    && item.State == candidate.State
                    && item.AttemptCount == candidate.AttemptCount
                    && item.LeaseToken == candidate.LeaseToken
                    && item.LeaseExpiresAtUtc == candidate.LeaseExpiresAtUtc
                    && item.DueAtUtc == candidate.DueAtUtc)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.State, targetState)
                        .SetProperty(item => item.DueAtUtc, nowUtc)
                        .SetProperty(item => item.FailureCode, failureCode)
                        .SetProperty(item => item.LeaseToken, (string?)null)
                        .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null),
                    cancellationToken);
            if (transaction is not null)
            {
                if (changed == 0)
                {
                    context.ChangeTracker.Clear();
                    continue;
                }
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                context.ChangeTracker.Clear();
            }
            recovered += changed;
        }

        return recovered;
    }

    public async Task<Guid?> FindStagedReceiptIdForReceiptAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.IntakeEvaluations
            .AsNoTracking()
            .Where(item => item.ProcessedReceiptId == intakeReceiptId)
            .OrderByDescending(item => item.Revision)
            .Select(item => (Guid?)item.StagedReceiptId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<Guid?> FindStagedReceiptIdForLinkAsync(
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ResolveStagedReceiptIdAsync(context, intakeReceiptId, cancellationToken);
    }

    /// <summary>
    /// The staged receipt behind a receipt for the link hand-off only: the
    /// latest evaluation naming it, or, when no evaluation was committed (the
    /// first attempt created the receipt and then failed), the staged receipt
    /// with the same exact source identity AND the same source hash. A
    /// contradictory hash is not this receipt's work and resolves to nothing.
    /// </summary>
    internal static async Task<Guid?> ResolveStagedReceiptIdAsync(
        PegasusDbContext context,
        Guid intakeReceiptId,
        CancellationToken cancellationToken)
    {
        var identity = await context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.Id == intakeReceiptId)
            .Select(item => new { item.SourceChannel, item.ExternalReceiptToken, item.SourceHash })
            .FirstOrDefaultAsync(cancellationToken);
        if (identity is null)
        {
            return null;
        }

        var viaEvaluation = await context.IntakeEvaluations
            .AsNoTracking()
            .Join(
                context.IntakeStagedReceipts.AsNoTracking(),
                evaluation => evaluation.StagedReceiptId,
                staged => staged.Id,
                (evaluation, staged) => new { evaluation, staged })
            .Where(item => item.evaluation.ProcessedReceiptId == intakeReceiptId
                && item.staged.SourceChannel == identity.SourceChannel
                && item.staged.ExternalReceiptToken == identity.ExternalReceiptToken
                && item.staged.SourceHash == identity.SourceHash)
            .OrderByDescending(item => item.evaluation.Revision)
            .Select(item => (Guid?)item.staged.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (viaEvaluation is not null)
        {
            return viaEvaluation;
        }

        return await context.IntakeStagedReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == identity.SourceChannel
                && item.ExternalReceiptToken == identity.ExternalReceiptToken
                && item.SourceHash == identity.SourceHash)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<Guid?> BoundReceiptIdAsync(
        PegasusDbContext context,
        Guid? processedReceiptId,
        string sourceChannel,
        string externalReceiptToken,
        string sourceHash,
        CancellationToken cancellationToken)
    {
        var receipts = context.IntakeReceipts
            .AsNoTracking()
            .Where(item => item.SourceChannel == sourceChannel
                && item.ExternalReceiptToken == externalReceiptToken
                && item.SourceHash == sourceHash);
        return await (processedReceiptId is { } id
                ? receipts.Where(item => item.Id == id)
                : receipts)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<long> ObservedLinkStampAsync(
        PegasusDbContext context,
        Guid stagedReceiptId,
        CancellationToken cancellationToken)
    {
        var identity = await context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => item.StagedReceiptId == stagedReceiptId)
            .Select(item => new
            {
                item.ProcessedReceiptId,
                item.StagedReceipt.SourceChannel,
                item.StagedReceipt.ExternalReceiptToken,
                item.StagedReceipt.SourceHash
            })
            .FirstOrDefaultAsync(cancellationToken);
        return identity is null
            ? 0
            : await LinkStampAsync(
                context,
                identity.ProcessedReceiptId,
                identity.SourceChannel,
                identity.ExternalReceiptToken,
                identity.SourceHash,
                lockAssociation: false,
                cancellationToken);
    }

    /// <summary>
    /// Identifies the receipt's active staff or agent link only when the
    /// retained receipt is bound to this staged source by channel, token and
    /// hash. Zero means no such link. A staff-declared destination written by
    /// this processor attempt is not an external hand-off. With
    /// <paramref name="lockAssociation"/> the association row (or its
    /// absence) is held for the transaction.
    /// </summary>
    private static async Task<long> LinkStampAsync(
        PegasusDbContext context,
        Guid? processedReceiptId,
        string sourceChannel,
        string externalReceiptToken,
        string sourceHash,
        bool lockAssociation,
        CancellationToken cancellationToken)
    {
        var receiptId = await BoundReceiptIdAsync(
            context,
            processedReceiptId,
            sourceChannel,
            externalReceiptToken,
            sourceHash,
            cancellationToken);
        if (receiptId is not { } id)
        {
            return 0;
        }

        var source = lockAssociation
            ? context.IntakeManualAssociations.FromSqlInterpolated(
                $"SELECT * FROM [IntakeManualAssociations] WITH (UPDLOCK, HOLDLOCK) WHERE [IntakeReceiptId] = {id}")
            : context.IntakeManualAssociations;
        var workerOwnedDeclaredLink = $"declared-destination:{id:N}";
        var version = await source
            .AsNoTracking()
            .Where(item => item.IntakeReceiptId == id
                && item.IsActive
                && item.ActorKind != nameof(ActorKind.SystemWorker)
                && item.LastOperationKey != workerOwnedDeclaredLink)
            .Select(item => (long?)item.Version)
            .FirstOrDefaultAsync(cancellationToken);
        return version is { } value ? value + 1 : 0;
    }

    /// <summary>
    /// A committed association makes the receipt's waiting work due now, in
    /// the association's own transaction after its rows are written (the
    /// order every writer here uses: association, then work row). Only pending
    /// or scheduled-retry work with a later due time moves; a holding-folder
    /// park is also brought forward and unparked when a Case link is committed.
    /// Attempts, evaluation and any active lease are untouched, and failed or
    /// completed work is never revived.
    /// </summary>
    internal static async Task<int> BringForwardForLinkAsync(
        PegasusDbContext context,
        Guid intakeReceiptId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (await ResolveStagedReceiptIdAsync(context, intakeReceiptId, cancellationToken) is not { } stagedReceiptId)
        {
            return 0;
        }

        return await context.IntakeWorkItems
            .Where(item => item.StagedReceiptId == stagedReceiptId
                && (item.State == "pending" || item.State == "retry_scheduled")
                && (item.DueAtUtc > nowUtc
                    || item.FailureCode == HoldingFolderNotFoundException.FailureCode))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.DueAtUtc, nowUtc)
                    .SetProperty(item => item.FailureCode,
                        item => item.FailureCode == HoldingFolderNotFoundException.FailureCode
                            ? null
                            : item.FailureCode),
                cancellationToken);
    }

    /// <summary>
    /// The earliest due item waiting for dispatch, read as one row.
    /// </summary>
    private static Task<Guid?> FindNextDispatchCandidateAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => (item.State == "pending" || item.State == "retry_scheduled")
                && item.FailureCode != HoldingFolderNotFoundException.FailureCode
                && item.DueAtUtc <= nowUtc)
            .OrderBy(item => item.DueAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The work item, read <c>UPDLOCK, HOLDLOCK</c> for the rest of the
    /// transaction. A work item has no concurrency token, so each claim and
    /// lease-guarded write reads it this way and a concurrent one waits.
    /// </summary>
    private static IQueryable<IntakeWorkItemEntity> Locked(PegasusDbContext context, Guid workItemId) =>
        context.IntakeWorkItems.FromSqlInterpolated(
            $"SELECT * FROM [IntakeWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {workItemId}");

    private static IQueryable<IntakeWorkItemEntity> LockedForReceipt(
        PegasusDbContext context,
        Guid stagedReceiptId) =>
        context.IntakeWorkItems.FromSqlInterpolated(
            $"SELECT * FROM [IntakeWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [StagedReceiptId] = {stagedReceiptId}");

    private static async Task<RecoveryCandidate[]> FindRecoveryCandidatesAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        DateTimeOffset staleDispatchedBeforeUtc,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        // A lease row is recoverable when its lease has expired; a dispatched
        // row once it has waited the stale age, which the DueAtUtc test below
        // already states. The order is the time each became recoverable, then
        // Id, so the due test and the cut are one statement.
        var staleDispatchedAgeMilliseconds = (nowUtc - staleDispatchedBeforeUtc).TotalMilliseconds;
        return await context.IntakeWorkItems
            .AsNoTracking()
            .Where(item => ((item.State == "dispatching" || item.State == "processing")
                    && item.LeaseExpiresAtUtc <= nowUtc)
                || (item.State == "dispatched"
                    && item.LeaseToken == null
                    && item.LeaseExpiresAtUtc == null
                    && item.DueAtUtc <= staleDispatchedBeforeUtc))
            .OrderBy(item => item.LeaseExpiresAtUtc
                ?? item.DueAtUtc.AddMilliseconds(staleDispatchedAgeMilliseconds))
            .ThenBy(item => item.Id)
            .Take(maximumItems)
            .Select(item => new RecoveryCandidate(
                item.Id,
                item.StagedReceiptId,
                item.State,
                item.AttemptCount,
                item.LeaseToken,
                item.LeaseExpiresAtUtc,
                item.DueAtUtc))
            .ToArrayAsync(cancellationToken);
    }

    private readonly record struct RecoveryCandidate(
        Guid Id,
        Guid StagedReceiptId,
        string State,
        int AttemptCount,
        string? LeaseToken,
        DateTimeOffset? LeaseExpiresAtUtc,
        DateTimeOffset DueAtUtc);

    private async Task UpdateDispatchClaimIfOwnedAsync(
        Guid workItemId,
        string leaseToken,
        IntakeWorkState targetState,
        DateTimeOffset dueAtUtc,
        bool clearFailure,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var targetStateCode = ToCode(targetState);
        var updated = await context.IntakeWorkItems
            .Where(item => item.Id == workItemId
                && item.LeaseToken == leaseToken
                && item.State == "dispatching")
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(item => item.State, targetStateCode);
                setters.SetProperty(item => item.DueAtUtc, dueAtUtc);
                setters.SetProperty(item => item.LeaseToken, (string?)null);
                setters.SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null);
                if (clearFailure)
                {
                    setters.SetProperty(item => item.FailureCode, (string?)null);
                }
            }, cancellationToken);
        if (updated == 1)
        {
            return;
        }

        if (updated != 0)
        {
            throw new InvalidDataException(
                "The intake dispatch claim update affected more than one work item.");
        }

        if (!await context.IntakeWorkItems.AnyAsync(
                item => item.Id == workItemId,
                cancellationToken))
        {
            throw new InvalidDataException("The intake dispatch work item does not exist.");
        }
    }

    private async Task UpdateClaimedAsync(
        Guid workItemId,
        string leaseToken,
        Action<IntakeWorkItemEntity> update,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var current = await context.IntakeWorkItems.Where(item => item.Id == workItemId && item.LeaseToken == leaseToken)
            .Select(item => new
            {
                Work = item,
                UnusedCaseId = context.Set<CaseImageFilingEntity>().Where(row =>
                    row.StagedReceiptId == item.StagedReceiptId && row.OwnsHash && row.VersionId == null
                    && !context.IntakeManualAssociations.Any(link => link.IntakeReceiptId == item.ProcessedReceiptId
                        && link.IsActive && link.CaseId == row.CaseId))
                    .Select(row => (Guid?)row.CaseId).FirstOrDefault(),
                IsMarkedPending = context.IntakeReceipts.Any(receipt => receipt.Id == item.ProcessedReceiptId
                    && receipt.FailureCode == EfIntakeReceiptStore.ReevaluationPendingCode)
            }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("The intake work item lease was lost before its state could be persisted.");
        update(current.Work);
        if (current.UnusedCaseId is { } caseId)
        {
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
            await ReleaseUnusedRosterAsync(context, caseId, current.Work.StagedReceiptId,
                current.Work.CompletedAtUtc!.Value, cancellationToken);
        }
        if (current.IsMarkedPending)
        {
            // An evaluation the receipt no longer took replaced nothing, so the
            // marker goes here, and a receipt still waiting for OCR says so again.
            var receiptId = current.Work.ProcessedReceiptId;
            await context.IntakeReceipts
                .Where(receipt => receipt.Id == receiptId
                    && receipt.FailureCode == EfIntakeReceiptStore.ReevaluationPendingCode)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(
                        receipt => receipt.FailureCode,
                        receipt => receipt.Decision == "ocr_required" ? "ocr_required" : null),
                    cancellationToken);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ReleaseAbandonedAsync(PegasusDbContext context, Guid stageId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A failure before receipt creation can leave the declared roster.
        // A later one can also leave the receipt's own unbound photographs.
        var work = await context.IntakeWorkItems.Where(row => row.StagedReceiptId == stageId)
            .Select(row => new
            {
                row.ProcessedReceiptId,
                Destination = context.IntakeManualAssociations
                    .Where(link => link.IntakeReceiptId == row.ProcessedReceiptId && link.IsActive)
                    .Select(link => (Guid?)link.CaseId).FirstOrDefault(),
                UnusedCaseId = context.Set<CaseImageFilingEntity>().Where(filing =>
                    filing.StagedReceiptId == stageId && filing.OwnsHash && filing.VersionId == null)
                    .Select(filing => (Guid?)filing.CaseId).FirstOrDefault()
            }).SingleOrDefaultAsync(cancellationToken);
        if (work is null)
        {
            return;
        }
        // A declared upload can have moved. Take both destinations in
        // the same order even for two uploads moving in opposite directions.
        if (work.UnusedCaseId is { } declared && declared != work.Destination)
        {
            if (work.Destination is { } target && target.CompareTo(declared) < 0)
            {
                await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, target, cancellationToken);
            }
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, declared, cancellationToken);
        }
        if (work.ProcessedReceiptId is { } receiptId && work.Destination is { } caseId)
        {
            await EfDocumentCustodyStore.ReleaseReceiptAsync(context, caseId, receiptId, now, cancellationToken);
        }
        if (work.UnusedCaseId is { } unused && unused != work.Destination)
        {
            await ReleaseUnusedRosterAsync(context, unused, stageId, now, cancellationToken);
        }
    }

    private static async Task ReleaseUnusedRosterAsync(PegasusDbContext context, Guid caseId, Guid stageId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The probe can precede a version binding or a link. Only track
        // owners still unbound and unused under the destination lock.
        var unused = await context.Set<CaseImageFilingEntity>().Where(row =>
            row.CaseId == caseId && row.StagedReceiptId == stageId && row.OwnsHash && row.VersionId == null
            && !context.IntakeWorkItems.Any(work => work.StagedReceiptId == stageId
                && context.IntakeManualAssociations.Any(link => link.IntakeReceiptId == work.ProcessedReceiptId
                    && link.IsActive && link.CaseId == caseId)))
            .ToArrayAsync(cancellationToken);
        await EfDocumentCustodyStore.ReleaseAsync(context, caseId, unused,
            unused.Select(row => row.Sha256).ToHashSet(StringComparer.OrdinalIgnoreCase), now, cancellationToken);
    }

    private sealed record SettlementIdentity(
        Guid? ProcessedReceiptId,
        string SourceChannel,
        string ExternalReceiptToken,
        string SourceHash);

    internal static IntakeStagedReceipt Map(IntakeStagedReceiptEntity entity) => new(
        entity.Id,
        entity.SourceFileName,
        entity.MediaType,
        entity.SourceLength,
        entity.SourceHash,
        new(EfIntakeReceiptStore.ParseSourceChannel(entity.SourceChannel), entity.ExternalReceiptToken),
        entity.ReceivedAtUtc,
        entity.Actor,
        entity.StorageKey,
        entity.StagedAtUtc,
        entity.DeclaredCaseId,
        EfIntakeReceiptStore.ParseDeclaredDocumentType(entity.DeclaredDocumentType));

    private static IntakeWorkItem Map(IntakeWorkItemEntity entity) => new(
        entity.Id,
        entity.StagedReceiptId,
        entity.OperationKey,
        ParseState(entity.State),
        entity.AttemptCount,
        entity.DueAtUtc,
        entity.LeaseToken,
        entity.LeaseExpiresAtUtc,
        entity.ProcessedReceiptId,
        entity.FailureCode,
        entity.ProcessedReceiptId is not null && entity.CompletedAtUtc is not null,
        entity.ProcessedReceiptId is not null && entity.CompletedAtUtc is null,
        HasCompleted: entity.CompletedAtUtc is not null);

    private static IntakeEvaluationRevision Map(IntakeEvaluationEntity entity) => new(
        entity.Id,
        entity.StagedReceiptId,
        entity.ProcessedReceiptId,
        entity.Revision,
        entity.EvaluatedAtUtc);

    internal static string ToCode(IntakeWorkState value) => value switch
    {
        IntakeWorkState.Pending => "pending",
        IntakeWorkState.Dispatching => "dispatching",
        IntakeWorkState.Dispatched => "dispatched",
        IntakeWorkState.Processing => "processing",
        IntakeWorkState.RetryScheduled => "retry_scheduled",
        IntakeWorkState.Completed => "completed",
        IntakeWorkState.Failed => "failed",
        _ => throw new InvalidOperationException($"Unknown IntakeWorkState value '{(int)value}'.")
    };

    internal static IntakeWorkState ParseState(string value) => value switch
    {
        "pending" => IntakeWorkState.Pending,
        "dispatching" => IntakeWorkState.Dispatching,
        "dispatched" => IntakeWorkState.Dispatched,
        "processing" => IntakeWorkState.Processing,
        "retry_scheduled" => IntakeWorkState.RetryScheduled,
        "completed" => IntakeWorkState.Completed,
        "failed" => IntakeWorkState.Failed,
        _ => throw new InvalidDataException($"Unknown persisted intake work state '{value}'.")
    };
}
