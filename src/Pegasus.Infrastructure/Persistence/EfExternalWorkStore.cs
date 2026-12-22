using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfExternalWorkStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    PrefetchedExternalWork? prefetched = null,
    ILogger<EfExternalWorkStore>? logger = null)
    : IExternalWorkStore, IQueuedExternalWorkReader, ICustodyRecoveryPersistence
{
    private readonly ILogger log = logger ?? NullLogger<EfExternalWorkStore>.Instance;

    public async Task<bool> HoldsProcessingLeaseAsync(
        Guid workItemId,
        string leaseToken,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty || string.IsNullOrWhiteSpace(leaseToken))
        {
            return false;
        }
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        return await context.ExternalWorkItems.AsNoTracking().AnyAsync(
            item => item.Id == workItemId
                && item.State == ExternalWorkStatePersistence.Processing
                && item.LeaseToken == leaseToken
                && item.LeaseExpiresAtUtc > now,
            cancellationToken);
    }

    public async Task<RetryCaseCustodyResult> RetryAsync(
        RetryCaseCustodyRequest request,
        string normalizedReason,
        string requestHash,
        CustodyRetryPolicyAuthority policy,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await FindRetryAsync(context, request, requestHash, cancellationToken);
        if (replay is not null)
        {
            return policy.Decide(new(
                OperationExists: true,
                OperationMatches: replay.Matches,
                replay.AfterVersion,
                CaseExists: false, null, WorkExists: false, null,
                AnotherRetryWon: false, null,
                CustodyAlreadyConfirmed: false,
                AuditReferenceExists: true));
        }

        // A Triage Case has no workflow: its Triage version and edit scope are
        // the authority for the retry.
        var authority = await CaseMutationGuard.LoadAsync(context, request.CaseId, cancellationToken);
        if (authority is null)
        {
            return policy.Decide(new(
                false, false, null, false, null, false, null, false, null, false, true));
        }
        // A closed Case may finish the first filing it owes: it stays closed.
        var anyLifecycleState = request.TargetKind == CustodyTargetKind.CaseSource;
        authority.RequireMutable(anyLifecycleState);
        var caseEntity = authority.Case;
        var kind = request.TargetKind == CustodyTargetKind.CaseSource
            ? ExternalWorkKinds.CreateCaseCustody
            : ExternalWorkKinds.CreateAuditReferenceCustody;
        var work = await context.ExternalWorkItems
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId && item.Kind == kind, cancellationToken);
        if (work is null)
        {
            return policy.Decide(new(
                false, false, null, true, authority.Version, false, null,
                false, null, false, true));
        }
        if (!string.Equals(work.State, ExternalWorkStatePersistence.Failed, StringComparison.Ordinal))
        {
            var winner = await context.CaseWorkflowEvents
                .AsNoTracking()
                .Where(item => item.CaseId == request.CaseId
                    && item.EventType == "custody_retry_requested")
                .OrderByDescending(item => item.OccurredAtUtc)
                .FirstOrDefaultAsync(cancellationToken);
            return policy.Decide(new(
                false, false, null, true, authority.Version, true, work.State,
                winner is not null, winner?.AfterVersion, false, true));
        }
        await authority.RequireStaffAuthorityAsync(
            context,
            request.Actor,
            request.ExpectedCaseVersion,
            request.EditLeaseToken,
            timeProvider.GetUtcNow(),
            anyLifecycleState,
            cancellationToken);
        if (request.TargetKind == CustodyTargetKind.CaseSource
            && string.Equals(caseEntity.CustodyState, "confirmed", StringComparison.Ordinal)
            || request.TargetKind == CustodyTargetKind.AuditReference
                && !string.IsNullOrWhiteSpace(caseEntity.AuditCustodyRemoteId))
        {
            return policy.Decide(new(
                false, false, null, true, authority.Version, true, work.State,
                false, null, true, true));
        }
        if (request.TargetKind == CustodyTargetKind.AuditReference
            && string.IsNullOrWhiteSpace(caseEntity.AuditReference))
        {
            return policy.Decide(new(
                false, false, null, true, authority.Version, true, work.State,
                false, null, false, false));
        }

        var decision = policy.Decide(new(
            false, false, null, true, authority.Version, true, work.State,
            false, null, false, true));
        if (decision.Outcome != RetryCaseCustodyOutcome.Pending)
        {
            return decision;
        }

        work.CaseRootCreationToken ??= CustodyCreationOwner.Create();
        if (!string.IsNullOrWhiteSpace(caseEntity.AuditReference))
        {
            work.AuditFolderCreationToken ??= CustodyCreationOwner.Create();
        }
        work.State = ExternalWorkStatePersistence.Pending;
        work.DueAtUtc = timeProvider.GetUtcNow();
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.CompletedAtUtc = null;
        work.FailureCode = null;
        work.FailureReason = null;
        var beforeVersion = authority.Version;
        authority.CompleteStaffMutation(context);
        var now = timeProvider.GetUtcNow();
        if (authority.Workflow is { } workflow)
        {
            context.CaseWorkflowEvents.Add(new()
            {
                Id = Guid.NewGuid(),
                CaseId = request.CaseId,
                Workflow = workflow,
                EventType = "custody_retry_requested",
                OperationKey = request.OperationKey,
                RequestHash = requestHash,
                ActorKind = request.Actor.Kind.ToString(),
                ViaConnector = request.Actor.ViaConnector,
                ActorSubjectId = request.Actor.SubjectId,
                ActorRolesJson = RolesJson(request.Actor),
                Reason = normalizedReason,
                OccurredAtUtc = now,
                BeforeVersion = beforeVersion,
                AfterVersion = workflow.Version,
                ResultJson = JsonSerializer.Serialize(new
                {
                    target = request.TargetKind.ToString(),
                    state = ExternalWorkStatePersistence.Pending
                })
            });
        }
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = request.CaseId,
            Case = caseEntity,
            EventType = "custody_retry_requested",
            Actor = request.Actor.SubjectId,
            Reason = normalizedReason,
            OccurredAtUtc = now,
            OperationKey = request.OperationKey,
            BeforeVersion = beforeVersion,
            AfterVersion = authority.Version
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = request.CaseId.ToString("D"),
            EventKind = "custody_retry_requested",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = RolesJson(request.Actor),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = request.OperationKey,
            Reason = normalizedReason,
            BeforeJson = JsonSerializer.Serialize(new { workflowVersion = beforeVersion }),
            AfterJson = JsonSerializer.Serialize(new
            {
                workflowVersion = authority.Version,
                state = ExternalWorkStatePersistence.Pending,
                requestHash
            }),
            PolicyVersion = "custody-recovery-v1"
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception exception) when (IsRetryConcurrencyConflict(exception))
        {
            return await ResolveConcurrentRetryAsync(request, requestHash, cancellationToken);
        }
        return new(RetryCaseCustodyOutcome.Pending, authority.Version,
            "Custody retry is pending.");
    }

    private async Task<RetryCaseCustodyResult> ResolveConcurrentRetryAsync(
        RetryCaseCustodyRequest request,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var verification = await contextFactory.CreateDbContextAsync(cancellationToken);
        var exact = await FindRetryAsync(verification, request, requestHash, cancellationToken);
        if (exact is { Matches: true })
        {
            return new(RetryCaseCustodyOutcome.Replay, exact.AfterVersion,
                "The original custody retry request is already pending.");
        }
        return new(RetryCaseCustodyOutcome.Conflict, null,
            "Another authorized custody retry changed the case. Reload before retrying.");
    }

    /// <summary>
    /// The earlier command of this operation key on the Case: its workflow
    /// event, or, for a retry on a Triage Case, which has no workflow, its
    /// Action History row.
    /// </summary>
    private static async Task<EarlierRetry?> FindRetryAsync(
        PegasusDbContext context,
        RetryCaseCustodyRequest request,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var workflowEvent = await context.CaseWorkflowEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId
                && item.OperationKey == request.OperationKey, cancellationToken);
        if (workflowEvent is not null)
        {
            return new(
                string.Equals(workflowEvent.EventType, "custody_retry_requested", StringComparison.Ordinal)
                    && string.Equals(workflowEvent.RequestHash, requestHash, StringComparison.Ordinal),
                workflowEvent.AfterVersion);
        }

        var aggregateId = request.CaseId.ToString("D");
        var afterJson = await context.ActionHistory
            .AsNoTracking()
            .Where(item => item.AggregateType == "case"
                && item.CorrelationId == request.OperationKey
                && item.AggregateId == aggregateId
                && item.EventKind == "custody_retry_requested")
            .Select(item => item.AfterJson)
            .FirstOrDefaultAsync(cancellationToken);
        if (afterJson is null)
        {
            return null;
        }

        using var recorded = JsonDocument.Parse(afterJson);
        return new(
            recorded.RootElement.TryGetProperty("requestHash", out var recordedHash)
                && string.Equals(recordedHash.GetString(), requestHash, StringComparison.Ordinal),
            recorded.RootElement.GetProperty("workflowVersion").GetInt64());
    }

    private sealed record EarlierRetry(bool Matches, long AfterVersion);

    private static bool IsRetryConcurrencyConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbUpdateConcurrencyException
                || current is SqlException { Number: 1205 or 2601 or 2627 })
            {
                return true;
            }
        }
        return false;
    }

    public async Task<QueuedExternalWork?> GetAsync(
        Guid workItemId,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "An external work item identifier is required.",
                nameof(workItemId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.ExternalWorkItems
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        prefetched?.Offer(row);
        return new QueuedExternalWork(row.Id, row.Kind);
    }

    public async Task<ExternalWorkDispatchClaim?> ClaimDispatchAsync(
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
            leaseDuration,
            TimeSpan.Zero);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        while (true)
        {
            var candidate = await FindNextCandidateAsync(context, nowUtc, cancellationToken);
            if (candidate is null)
            {
                return null;
            }

            var selected = candidate.Value;
            var isFiling = selected.Kind is ExternalWorkKinds.CreateCaseCustody or ExternalWorkKinds.CreateAuditReferenceCustody
                or ExternalWorkKinds.CreateImageCaseCustody or ExternalWorkKinds.MergeImageCaseCustody or ExternalWorkKinds.CopyTriageCaseFiles;
            var targetKey = selected.CaseId is { } target ? EfCaseFolderHold.OperationKey(target) : null;
            var sourceKey = selected.SourceCaseId is { } source ? EfCaseFolderHold.OperationKey(source) : null;
            var leaseToken = Guid.NewGuid().ToString("N");
            var leaseExpiresAtUtc = nowUtc.Add(leaseDuration);
            var claimed = await context.ExternalWorkItems
                .Where(item => item.Id == selected.Id
                    && item.State == selected.State
                    && item.DueAtUtc == selected.DueAtUtc
                    && item.LeaseToken == selected.LeaseToken
                    && item.LeaseExpiresAtUtc == selected.LeaseExpiresAtUtc
                    && (!isFiling || !context.ExternalWorkItems.Any(hold =>
                        (hold.OperationKey == targetKey || hold.OperationKey == sourceKey) && hold.State != "completed")))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Dispatching)
                    .SetProperty(item => item.LeaseToken, leaseToken)
                    .SetProperty(item => item.LeaseExpiresAtUtc, leaseExpiresAtUtc)
                    .SetProperty(item => item.FailureCode, (string?)null)
                    .SetProperty(item => item.FailureReason, (string?)null),
                    cancellationToken);
            if (claimed == 1)
            {
                return new(selected.Id, leaseToken);
            }
        }
    }

    public async Task<ExternalWorkDispatchClaim?> ClaimDispatchAsync(
        Guid workItemId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException("An external work item identifier is required.", nameof(workItemId));
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var owner = await context.ExternalWorkItems.AsNoTracking().Where(item => item.Id == workItemId)
            .Select(item => new { item.CaseId, item.SourceCaseId }).SingleOrDefaultAsync(cancellationToken);
        var targetKey = owner?.CaseId is { } target ? EfCaseFolderHold.OperationKey(target) : null;
        var sourceKey = owner?.SourceCaseId is { } source ? EfCaseFolderHold.OperationKey(source) : null;
        var leaseToken = Guid.NewGuid().ToString("N");
        var leaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        var claimed = await context.ExternalWorkItems
            .Where(item => item.Id == workItemId
                && item.State == ExternalWorkStatePersistence.Pending
                && item.DueAtUtc <= nowUtc
                && (!(item.Kind == ExternalWorkKinds.CreateCaseCustody
                        || item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody
                        || item.Kind == ExternalWorkKinds.CreateImageCaseCustody
                        || item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                        || item.Kind == ExternalWorkKinds.CopyTriageCaseFiles)
                    || !context.ExternalWorkItems.Any(hold => (hold.OperationKey == targetKey || hold.OperationKey == sourceKey)
                        && hold.State != ExternalWorkStatePersistence.Completed)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ExternalWorkStatePersistence.Dispatching)
                .SetProperty(item => item.LeaseToken, leaseToken)
                .SetProperty(item => item.LeaseExpiresAtUtc, leaseExpiresAtUtc)
                .SetProperty(item => item.FailureCode, (string?)null)
                .SetProperty(item => item.FailureReason, (string?)null),
                cancellationToken);
        return claimed == 1 ? new(workItemId, leaseToken) : null;
    }

    public async Task MarkDispatchedAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dispatchedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateLease(workItemId, leaseToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var updated = await context.ExternalWorkItems
            .Where(item => item.Id == workItemId
                && item.State == ExternalWorkStatePersistence.Dispatching
                && item.LeaseToken == leaseToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ExternalWorkStatePersistence.Queued)
                .SetProperty(item => item.DueAtUtc, dispatchedAtUtc)
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(item => item.FailureCode, (string?)null)
                .SetProperty(item => item.FailureReason, (string?)null),
                cancellationToken);
        if (updated == 0)
        {
            await EnsureWorkExistsAsync(context, workItemId, cancellationToken);
        }
    }

    public async Task ReleaseDispatchAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateLease(workItemId, leaseToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var updated = await context.ExternalWorkItems
            .Where(item => item.Id == workItemId
                && item.State == ExternalWorkStatePersistence.Dispatching
                && item.LeaseToken == leaseToken)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ExternalWorkStatePersistence.Pending)
                .SetProperty(item => item.DueAtUtc, dueAtUtc)
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(item => item.FailureCode, "queue_dispatch_failure")
                .SetProperty(
                    item => item.FailureReason,
                    "The external work identifier could not be confirmed in the queue."),
                cancellationToken);
        if (updated == 0)
        {
            await EnsureWorkExistsAsync(context, workItemId, cancellationToken);
        }
    }

    public async Task MarkPoisonedAsync(
        Guid workItemId,
        DateTimeOffset failedAtUtc,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "An external work item identifier is required.",
                nameof(workItemId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var lockedCaseId = await CaseToLockAsync(context, workItemId, cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await LockWithCaseAsync(context, lockedCaseId, workItemId, cancellationToken);
        var work = await context.ExternalWorkItems
            .Include(item => item.Case)
            .Include(item => item.ImageIntake)
            .SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken)
            ?? throw new InvalidOperationException("The external work item is unavailable.");
        if (work.State is ExternalWorkStatePersistence.Completed or ExternalWorkStatePersistence.Failed)
        {
            return;
        }
        var workflow = work.CaseId is { } workflowCaseId
            ? await context.CaseWorkflows
                .SingleOrDefaultAsync(item => item.CaseId == workflowCaseId, cancellationToken)
            : null;

        switch (work.Kind)
        {
            case ExternalWorkKinds.CreateCaseCustody:
                if (string.Equals(work.Case!.CustodyState, "confirmed", StringComparison.Ordinal))
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Case evidence storage could not complete after queue delivery failed.");
                await FailCaseStorageAsync(
                    context,
                    work,
                    workflow,
                    "Case evidence storage could not complete after queue delivery failed.",
                    $"{work.OperationKey}:poisoned:{workflow?.Version}",
                    failedAtUtc,
                    cancellationToken);
                break;

            case ExternalWorkKinds.CreateAuditReferenceCustody:
                if (!string.IsNullOrWhiteSpace(work.Case!.AuditCustodyRemoteId))
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Case evidence storage could not complete after queue delivery failed.");
                if (workflow is not null)
                {
                    var beforeAuditVersion = workflow.Version;
                    context.CaseHistory.Add(new()
                    {
                        Id = Guid.NewGuid(),
                        CaseId = workflow.CaseId,
                        EventType = "audit_custody_failed",
                        Actor = "system",
                        Reason = "Case evidence storage could not complete after queue delivery failed.",
                        OccurredAtUtc = failedAtUtc,
OperationKey = $"{work.OperationKey}:poisoned:{beforeAuditVersion}",
                        BeforeVersion = beforeAuditVersion,
                        AfterVersion = workflow.Version
                    });
                }
                break;

            case ExternalWorkKinds.CreateImageCaseCustody:
                if (work.ImageIntake is { CustodyState: ImageCustodyStates.Confirmed or ImageCustodyStates.Merged })
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Image evidence storage could not complete after queue delivery failed.");
                if (work.ImageIntake is not null)
                {
                    work.ImageIntake.CustodyState = ImageCustodyStates.Failed;
                }
                break;

            case ExternalWorkKinds.MergeImageCaseCustody:
                if (work.ImageIntake is { CustodyState: ImageCustodyStates.Merged })
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Image evidence could not be folded after queue delivery failed.");
                break;

            case ExternalWorkKinds.CaseFolderHold:
                RearmFolderHold(work, failedAtUtc);
                break;

            case ExternalWorkKinds.CopyTriageCaseFiles:
                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Triage Case files could not be copied after queue delivery failed.");
                break;

            case ExternalWorkKinds.VehicleLookup:
                FailWork(
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "Vehicle lookup exhausted the queue retry policy.");
                break;

            case ExternalWorkKinds.IntakeOcr:
                await FailOcrAsync(
                    context,
                    work,
                    failedAtUtc,
                    "queue_poisoned",
                    "OCR processing exhausted the queue retry policy.",
                    cancellationToken);
                break;

            case ExternalWorkKinds.DashboardPhoto:
                await CompleteDashboardFailureAsync(context, work, failedAtUtc, "queue_poisoned", cancellationToken);
                break;

            default:
                FailWork(
                    work,
                    failedAtUtc,
                    "unknown_external_work_kind",
                    "The persisted external-work kind is not recognized and was denied.");
                break;
        }

        await EfDocumentCustodyStore.ReleaseFailedWorkAsync(context, work, failedAtUtc, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task FailProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset failedAtUtc,
        string failureCode,
        string failureReason,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "An external work item identifier is required.",
                nameof(workItemId));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureReason);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var lockedCaseId = await CaseToLockAsync(context, workItemId, cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await LockWithCaseAsync(context, lockedCaseId, workItemId, cancellationToken);
        var work = await context.ExternalWorkItems
            .Include(item => item.Case)
            .Include(item => item.ImageIntake)
            .SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken)
            ?? throw new InvalidOperationException("The external work item is unavailable.");
        if (work.State is ExternalWorkStatePersistence.Completed or ExternalWorkStatePersistence.Failed)
        {
            return;
        }
        var now = timeProvider.GetUtcNow();
        if (!string.Equals(work.State, ExternalWorkStatePersistence.Processing, StringComparison.Ordinal)
            || !string.Equals(work.LeaseToken, leaseToken, StringComparison.Ordinal)
            || work.LeaseExpiresAtUtc <= now)
        {
            return;
        }
        var workflow = work.CaseId is { } workflowCaseId
            ? await context.CaseWorkflows
                .SingleOrDefaultAsync(item => item.CaseId == workflowCaseId, cancellationToken)
            : null;

        switch (work.Kind)
        {
            case ExternalWorkKinds.CreateCaseCustody:
                if (string.Equals(work.Case!.CustodyState, "confirmed", StringComparison.Ordinal))
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(work, failedAtUtc, failureCode, failureReason);
                await FailCaseStorageAsync(
                    context,
                    work,
                    workflow,
                    failureReason,
                    $"{work.OperationKey}:failed:{work.AttemptCount}",
                    failedAtUtc,
                    cancellationToken);
                break;

            case ExternalWorkKinds.CreateAuditReferenceCustody:
                if (!string.IsNullOrWhiteSpace(work.Case!.AuditCustodyRemoteId))
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                FailWork(work, failedAtUtc, failureCode, failureReason);
                if (workflow is not null)
                {
                    var beforeAuditVersion = workflow.Version;
                    context.CaseHistory.Add(new()
                    {
                        Id = Guid.NewGuid(),
                        CaseId = workflow.CaseId,
                        EventType = "audit_custody_failed",
                        Actor = "system",
                        Reason = failureReason,
                        OccurredAtUtc = failedAtUtc,
                        OperationKey = $"{work.OperationKey}:failed:{work.AttemptCount}",
                        BeforeVersion = beforeAuditVersion,
                        AfterVersion = workflow.Version
                    });
                }
                break;

            case ExternalWorkKinds.CreateImageCaseCustody:
                if (work.ImageIntake is { CustodyState: ImageCustodyStates.Confirmed or ImageCustodyStates.Merged })
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                if (!TryRearmImageCustody(work, failedAtUtc, failureCode, failureReason))
                {
                    FailWork(work, failedAtUtc, failureCode, failureReason);
                    if (work.ImageIntake is not null)
                    {
                        work.ImageIntake.CustodyState = ImageCustodyStates.Failed;
                    }
                }
                break;

            case ExternalWorkKinds.MergeImageCaseCustody:
                if (work.ImageIntake is { CustodyState: ImageCustodyStates.Merged })
                {
                    CompletePoisonReplay(work, failedAtUtc);
                    break;
                }

                if (!TryRearmImageCustody(work, failedAtUtc, failureCode, failureReason))
                {
                    // The image-case folder still holds the evidence, so the
                    // intake's custody state stays an honest "confirmed"; only
                    // the fold itself is recorded as failed.
                    FailWork(work, failedAtUtc, failureCode, failureReason);
                }
                break;

            case ExternalWorkKinds.CaseFolderHold:
                RearmFolderHold(work, failedAtUtc);
                break;

            case ExternalWorkKinds.CopyTriageCaseFiles:
                // A storage outage retries on the image custody schedule; the
                // Triage Case still holds every file, so nothing is lost.
                if (!TryRearmImageCustody(work, failedAtUtc, failureCode, failureReason))
                {
                    FailWork(work, failedAtUtc, failureCode, failureReason);
                }
                break;

            case ExternalWorkKinds.IntakeOcr:
                await FailOcrAsync(
                    context,
                    work,
                    failedAtUtc,
                    failureCode,
                    failureReason,
                    cancellationToken);
                break;

            case ExternalWorkKinds.DashboardPhoto:
                await CompleteDashboardFailureAsync(context, work, failedAtUtc, failureCode, cancellationToken);
                break;

            default:
                FailWork(work, failedAtUtc, failureCode, failureReason);
                break;
        }

        await EfDocumentCustodyStore.ReleaseFailedWorkAsync(context, work, failedAtUtc, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// One guarded update: it changes the row only while this attempt holds
    /// the processing lease, and takes back the attempt its claim counted.
    /// </summary>
    public async Task DeferProcessingAsync(
        Guid workItemId,
        string leaseToken,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateLease(workItemId, leaseToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var deferred = await context.ExternalWorkItems
            .Where(item => item.Id == workItemId
                && item.State == ExternalWorkStatePersistence.Processing
                && item.LeaseToken == leaseToken
                && item.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ExternalWorkStatePersistence.Pending)
                .SetProperty(item => item.DueAtUtc, dueAtUtc)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount - 1)
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                .SetProperty(item => item.FailureCode, (string?)null)
                .SetProperty(item => item.FailureReason, (string?)null),
                cancellationToken);
        if (deferred == 1 && dueAtUtc == EfCaseFolderHold.ParkedUntil)
        {
            await EfDocumentCustodyStore.ReleaseHeldTriageImagesAsync(
                context, contextFactory, workItemId, now, log, cancellationToken);
        }
    }

    private static async Task FailOcrAsync(
        PegasusDbContext context,
        ExternalWorkItemEntity work,
        DateTimeOffset failedAtUtc,
        string failureCode,
        string failureReason,
        CancellationToken cancellationToken)
    {
        var operation = await context.Set<IntakeOcrOperationEntity>()
            .SingleOrDefaultAsync(item => item.Id == work.Id, cancellationToken);
        if (operation is null)
        {
            FailWork(
                work,
                failedAtUtc,
                "ocr_operation_unavailable",
                "The OCR operation paired with this external work item is unavailable.");
            return;
        }

        if (operation.State == nameof(IntakeOcrState.Completed))
        {
            CompletePoisonReplay(work, failedAtUtc);
            return;
        }

        var uncertain = operation.State is nameof(IntakeOcrState.Processing)
            or nameof(IntakeOcrState.Unknown)
            || !string.IsNullOrWhiteSpace(operation.ProviderOperationId);
        if (operation.State != nameof(IntakeOcrState.Failed))
        {
            operation.State = uncertain
                ? nameof(IntakeOcrState.Unknown)
                : nameof(IntakeOcrState.Failed);
            operation.LastError = $"{failureCode}: {failureReason}";
            operation.RetryAtUtc = null;
            operation.Version++;
        }

        FailWork(work, failedAtUtc, failureCode, failureReason);
    }

    private static bool TryRearmImageCustody(
        ExternalWorkItemEntity work,
        DateTimeOffset failedAtUtc,
        string failureCode,
        string failureReason)
    {
        if (ImageCustodyRetryPolicy.NextAttemptDelay(work.AttemptCount, failureCode)
            is not { } delay)
        {
            return false;
        }

        work.State = ExternalWorkStatePersistence.Pending;
        work.DueAtUtc = failedAtUtc.Add(delay);
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.FailureCode = failureCode;
        work.FailureReason = failureReason;
        return true;
    }

    private static async Task CompleteDashboardFailureAsync(PegasusDbContext context, ExternalWorkItemEntity work,
        DateTimeOffset completedAtUtc, string receipt, CancellationToken cancellationToken)
    {
        if (work.CaseId is { } photoCaseId
            && EfDashboardPhotoWorkStore.TryParseKey(work.OperationKey, out var keyCaseId, out var photoAssetId)
            && keyCaseId == photoCaseId)
            await EfDashboardPhotoWorkStore.RecordFailureAsync(context, photoCaseId, photoAssetId,
                Pegasus.Core.ImageIntake.DashboardDeclineReason.RecognitionFailure, cancellationToken);
        CompletePoisonReplay(work, completedAtUtc);
        work.ExternalReceipt = receipt;
    }

    private static void CompletePoisonReplay(
        ExternalWorkItemEntity work,
        DateTimeOffset completedAtUtc)
    {
        work.State = ExternalWorkStatePersistence.Completed;
        work.CompletedAtUtc ??= completedAtUtc;
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.FailureCode = null;
        work.FailureReason = null;
    }

    private static void RearmFolderHold(ExternalWorkItemEntity work, DateTimeOffset now)
    {
        work.State = ExternalWorkStatePersistence.Pending;
        work.DueAtUtc = now + EfCaseFolderHold.RecheckInterval;
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.FailureCode = null;
        work.FailureReason = null;
    }

    private static void FailWork(
        ExternalWorkItemEntity work,
        DateTimeOffset failedAtUtc,
        string failureCode,
        string failureReason)
    {
        work.State = ExternalWorkStatePersistence.Failed;
        work.DueAtUtc = failedAtUtc;
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;
        work.FailureCode = failureCode;
        work.FailureReason = failureReason;
    }

    public async Task PrepareDispatchAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A host killed during the Box recheck leaves its lease behind. The
        // ten-minute expiry makes the one hold due again without manual repair.
        await context.ExternalWorkItems.Where(item => item.Kind == ExternalWorkKinds.CaseFolderHold
                && item.State == ExternalWorkStatePersistence.Processing && item.LeaseExpiresAtUtc <= nowUtc)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.State, ExternalWorkStatePersistence.Pending)
                .SetProperty(item => item.DueAtUtc, nowUtc)
                .SetProperty(item => item.LeaseToken, (string?)null)
                .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null), cancellationToken);
        // A hold can complete while an already-dispatched job is parking.
        // Start with the active set and re-arm only work with no held Case.
        var heldCases = await EfCaseFolderHold.Active(context).AsNoTracking()
            .Where(item => item.WorkId != null).Select(item => item.WorkId!.Value).ToArrayAsync(cancellationToken);
        if (heldCases.Length != 0)
        {
            await EfDocumentCustodyStore.ReleaseHeldTriageImagesAsync(
                context, contextFactory, null, nowUtc, log, cancellationToken);
        }
        await context.ExternalWorkItems.Where(item => item.State == ExternalWorkStatePersistence.Pending
                && item.DueAtUtc == EfCaseFolderHold.ParkedUntil
                && (!item.CaseId.HasValue || !heldCases.Contains(item.CaseId.Value))
                && (!item.SourceCaseId.HasValue || !heldCases.Contains(item.SourceCaseId.Value)))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.DueAtUtc, nowUtc), cancellationToken);
    }

    /// <summary>
    /// The earliest available item, from two one-row reads: the earliest due
    /// pending item, and the dispatching item whose lease ran out first. A
    /// dispatching item with no lease expiry sorts first, so it is available
    /// at once.
    /// </summary>
    private static async Task<DispatchCandidate?> FindNextCandidateAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        // Read the small active set once, before considering any candidate.
        var heldCases = await EfCaseFolderHold.Active(context).AsNoTracking()
            .Where(item => item.WorkId != null).Select(item => item.WorkId!.Value)
            .ToArrayAsync(cancellationToken);
        // A Case's automatic requests are the Web host's own work
        // (EfAutomaticRequestStore), never dispatched to the Worker.
        var pending = await context.ExternalWorkItems
            .AsNoTracking()
            .Where(item => item.State == ExternalWorkStatePersistence.Pending
                && !EfAutomaticRequestStore.WorkKinds.Contains(item.Kind)
                && item.DueAtUtc <= nowUtc
                // Only a retry of the failed Case custody can make progress.
                // Leave the fold pending until its destination is recorded.
                // A failed source folder still follows its own failure path.
                && !(item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                    && context.Cases.Any(owner => owner.Id == item.CaseId
                        && owner.CustodyState == "failed" && owner.CustodyRootRemoteId == null)
                    && context.ImageIntakes.Any(image => image.Id == item.ImageIntakeId
                        && image.CustodyRootRemoteId != null))
                && (!(item.Kind == ExternalWorkKinds.CreateCaseCustody
                        || item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody
                        || item.Kind == ExternalWorkKinds.CreateImageCaseCustody
                        || item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                        || item.Kind == ExternalWorkKinds.CopyTriageCaseFiles)
                    || (!item.CaseId.HasValue || !heldCases.Contains(item.CaseId.Value))
                        && (!item.SourceCaseId.HasValue || !heldCases.Contains(item.SourceCaseId.Value))))
            .OrderBy(item => item.DueAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => new DispatchCandidate(
                item.Id,
                item.State,
                item.DueAtUtc,
                item.LeaseToken,
                item.LeaseExpiresAtUtc,
                item.Kind,
                item.CaseId,
                item.SourceCaseId))
            .Take(1)
            .ToListAsync(cancellationToken);
        var expired = await context.ExternalWorkItems
            .AsNoTracking()
            .Where(item => item.State == ExternalWorkStatePersistence.Dispatching
                && (item.LeaseExpiresAtUtc == null || item.LeaseExpiresAtUtc <= nowUtc)
                && (!(item.Kind == ExternalWorkKinds.CreateCaseCustody
                        || item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody
                        || item.Kind == ExternalWorkKinds.CreateImageCaseCustody
                        || item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                        || item.Kind == ExternalWorkKinds.CopyTriageCaseFiles)
                    || (!item.CaseId.HasValue || !heldCases.Contains(item.CaseId.Value))
                        && (!item.SourceCaseId.HasValue || !heldCases.Contains(item.SourceCaseId.Value))))
            .OrderBy(item => item.LeaseExpiresAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => new DispatchCandidate(
                item.Id,
                item.State,
                item.DueAtUtc,
                item.LeaseToken,
                item.LeaseExpiresAtUtc,
                item.Kind,
                item.CaseId,
                item.SourceCaseId))
            .Take(1)
            .ToListAsync(cancellationToken);
        DispatchCandidate? next = pending.Count == 0 ? null : pending[0];
        if (expired.Count != 0 && (next is null || Compare(expired[0], next.Value) < 0))
        {
            next = expired[0];
        }

        return next;
    }

    private static int Compare(DispatchCandidate left, DispatchCandidate right)
    {
        var leftAvailableAtUtc = left.State == ExternalWorkStatePersistence.Pending
            ? left.DueAtUtc
            : left.LeaseExpiresAtUtc ?? DateTimeOffset.MinValue;
        var rightAvailableAtUtc = right.State == ExternalWorkStatePersistence.Pending
            ? right.DueAtUtc
            : right.LeaseExpiresAtUtc ?? DateTimeOffset.MinValue;
        var comparison = leftAvailableAtUtc.CompareTo(rightAvailableAtUtc);
        return comparison != 0 ? comparison : left.Id.CompareTo(right.Id);
    }

    /// <summary>
    /// Takes the work item's row <c>UPDLOCK, HOLDLOCK</c> for the rest of the
    /// caller's transaction. A work item has no concurrency token, so a
    /// lease-guarded write locks it before reading it.
    /// </summary>
    internal static Task LockAsync(
        PegasusDbContext context,
        Guid workItemId,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ExternalWorkItems] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {workItemId}",
            cancellationToken);

    /// <summary>
    /// The Case whose lock work takes when its end changes the Case: the
    /// filing that creates its folder, which its readiness is decided from,
    /// and the work that files into it. Null for any other kind of work, which
    /// leaves the Case unlocked. A work item's kind and Case never change, so
    /// this is read before the transaction, whose first statement is a lock.
    /// </summary>
    private static Task<Guid?> CaseToLockAsync(
        PegasusDbContext context,
        Guid workItemId,
        CancellationToken cancellationToken) =>
        context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.Id == workItemId
                && (item.Kind == ExternalWorkKinds.CreateCaseCustody
                    || item.Kind == ExternalWorkKinds.MergeImageCaseCustody
                    || item.Kind == ExternalWorkKinds.CopyTriageCaseFiles))
            .Select(item => item.CaseId)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>
    /// Takes the Case's lock, where the work has one to take, and then the
    /// work item's (<see cref="LockAsync"/>), the order a retry takes them in.
    /// </summary>
    internal static async Task LockWithCaseAsync(
        PegasusDbContext context,
        Guid? caseId,
        Guid workItemId,
        CancellationToken cancellationToken)
    {
        if (caseId is { } owner)
        {
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, owner, cancellationToken);
        }

        await LockAsync(context, workItemId, cancellationToken);
    }

    /// <summary>
    /// Records that the Case's first filing failed. It takes only a Case in
    /// Review with no Engineer back to Not ready; any other keeps its stage,
    /// its chase and its reason, and shows the failure.
    /// </summary>
    private static async Task FailCaseStorageAsync(
        PegasusDbContext context,
        ExternalWorkItemEntity work,
        CaseWorkflowEntity? workflow,
        string reason,
        string operationKey,
        DateTimeOffset failedAtUtc,
        CancellationToken cancellationToken)
    {
        work.Case!.CustodyState = CaseReadinessReads.CustodyFailed;
        if (workflow is null)
        {
            return;
        }

        var beforeVersion = workflow.Version;
        await CaseInstructionCompleteness.ReturnUnstoredFromReviewAsync(
            context, workflow, failedAtUtc, cancellationToken);
        CaseMutationGuard.Advance(workflow);
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            EventType = "custody_failed",
            Actor = "system",
            Reason = reason,
            OccurredAtUtc = failedAtUtc,
            OperationKey = operationKey,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version
        });
    }

    private static async Task EnsureWorkExistsAsync(
        PegasusDbContext context,
        Guid workItemId,
        CancellationToken cancellationToken)
    {
        if (!await context.ExternalWorkItems
                .AsNoTracking()
                .AnyAsync(item => item.Id == workItemId, cancellationToken))
        {
            throw new InvalidOperationException("The external work item is unavailable.");
        }
    }

    private static void ValidateLease(Guid workItemId, string leaseToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "An external work item identifier is required.",
                nameof(workItemId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
    }

    private static string RolesJson(ActionActor actor) => JsonSerializer.Serialize(
        actor.Roles.OrderBy(role => role).Select(role => role.ToString()).ToArray());

    private readonly record struct DispatchCandidate(
        Guid Id,
        string State,
        DateTimeOffset DueAtUtc,
        string? LeaseToken,
        DateTimeOffset? LeaseExpiresAtUtc,
        string Kind,
        Guid? CaseId,
        Guid? SourceCaseId);
}
