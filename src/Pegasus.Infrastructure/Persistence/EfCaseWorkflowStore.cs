using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed partial class EfCaseWorkflowStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : ICaseWorkflowStore, IAutoLinkReportEvidenceStore, ICaseDueWorkStore, ICaseArchiveStore,
    ICaseClosureReasonQueries
{
    internal const string ReturnedToEngineerEvent = "case_returned_to_engineer";
    internal const string ClaimLeaseOperationKind = "claim";
    internal const string ReleaseLeaseOperationKind = "release";

    public async Task<CaseWorkflowRecord?> GetAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await WorkflowQuery(context, tracking: false)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<IReadOnlyDictionary<Guid, CaseWorkflowRecord>> GetManyAsync(
        IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseIds);
        if (caseIds.Count == 0)
        {
            return new Dictionary<Guid, CaseWorkflowRecord>();
        }

        var ids = caseIds.Distinct().ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var records = await WorkflowQuery(context, tracking: false)
            .Where(item => ids.Contains(item.CaseId)).ToListAsync(cancellationToken);
        return records.ToDictionary(item => item.CaseId, Map);
    }

    /// <summary>
    /// The reason on the Case's latest close event of that outcome, the event
    /// <see cref="CloseAsync"/> writes.
    /// </summary>
    async Task<string?> ICaseClosureReasonQueries.GetAsync(
        Guid caseId, CaseClosureOutcome outcome, CancellationToken cancellationToken)
    {
        var eventType = $"case_closed_{outcome}";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == eventType)
            .OrderByDescending(item => item.AfterVersion)
            .Select(item => item.Reason)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, Guid?>> GetAssignedEngineersAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseIds);
        if (caseIds.Count == 0)
        {
            return new Dictionary<Guid, Guid?>();
        }

        var ids = caseIds.Distinct().ToArray();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => ids.Contains(item.CaseId))
            .ToDictionaryAsync(item => item.CaseId, item => item.AssignedEngineerId, cancellationToken);
    }

    public async Task<bool> HasOperationAsync(
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var normalizedOperationKey = operationKey.Trim();
        // One round trip: the key is in the history or in the lease operations.
        return await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.OperationKey == normalizedOperationKey)
            .Select(item => item.OperationKey)
            .Concat(context.CaseEditLeaseOperations.AsNoTracking()
                .Where(item => item.CaseId == caseId && item.OperationKey == normalizedOperationKey)
                .Select(item => item.OperationKey))
            .AnyAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CaseDueWork>> GetDueAsync(
        DateTimeOffset asOfUtc,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (page < 1 || pageSize is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(page));
        }

        var asOfUtcTicks = asOfUtc.ToUniversalTime().UtcDateTime.Ticks;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.CaseDueWork.AsNoTracking()
            .Include(item => item.Workflow)
            .ThenInclude(workflow => workflow.Case)
            .Where(item => item.Workflow.ArchivedAtUtc == null
                && item.State == nameof(CaseDueWorkState.Scheduled)
                && item.NextChaseAtUtc != null
                && item.NextChaseAtUtcTicks != null
                && item.NextChaseAtUtcTicks <= asOfUtcTicks)
            .OrderBy(item => item.NextChaseAtUtcTicks)
            .ThenBy(item => item.CaseId)
            .Skip(checked((page - 1) * pageSize))
            .Take(pageSize)
            .ToArrayAsync(cancellationToken);
        return entities.Select(Map).ToArray();
    }

    public async Task<CaseEditLease> ClaimAsync(
        ClaimCaseEditLeaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);

        var operationKey = request.OperationKey.Trim();
        var requestHash = LeaseOperationRequestHash(
            ClaimLeaseOperationKind,
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            operationKey,
            leaseToken: null,
            takeOver: request.TakeOver);
        var now = timeProvider.GetUtcNow();
        var replay = await FindLeaseOperationAsync(
            context,
            request.CaseId,
            operationKey,
            cancellationToken);
        if (replay is not null)
        {
            EnsureLeaseReplay(
                replay,
                ClaimLeaseOperationKind,
                requestHash,
                request.CaseId,
                operationKey);
            return ReadLeaseReplayOrThrow(
                workflow,
                replay,
                request.Actor,
                operationKey,
                now);
        }

        CaseMutationGuard.RequireNotArchived(workflow);
        // A page rendered before the Case moved on still enters edit mode: the claim writes no
        // Case data, the lease is issued at the Case's current version, and the page is drawn
        // again at that version before the first edit. A system write never stops a member of
        // staff's edit session from starting (operator, 6 October 2026); only a version from the
        // future is refused, as it is for every write under the lease.
        CaseMutationGuard.RequireVersionUnderLease(workflow, request.ExpectedVersion);
        ActorKind? previousHolderKind = Enum.TryParse<ActorKind>(workflow.EditLeaseHolderKind, out var parsedKind)
            ? parsedKind
            : null;
        var liveHolder = CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, now)
            ? workflow.EditLeaseHolder
            : null;
        // A live lease refuses every claim that does not explicitly take it over, including the
        // holder's own from a one-off command elsewhere, which must never end the holder's edit
        // session. The Case page resumes the holder's lease before it ever claims. Another
        // holder's lease is taken over only as a request makes it: the holder's own
        // explicit take-back rotates their lease and is never a takeover. The Automation Actor
        // never resumes, so its sessions never take one another's lease back.
        var retainedRequest = CaseMutationGuard.RetainedRequest(workflow);
        if (liveHolder is not null
            && (!request.TakeOver
                || !(CaseEditAuthority.CanResume(
                        previousHolderKind, liveHolder, workflow.EditLeaseExpiresAtUtc, request.Actor, now)
                    || CaseEditAuthority.CanTakeOver(
                        previousHolderKind,
                        liveHolder,
                        workflow.EditLeaseExpiresAtUtc,
                        request.Actor,
                        retainedRequest,
                        now))))
        {
            throw new CaseEditLeaseConflictException(request.CaseId, workflow.Version);
        }

        // Only a lease taken from a colleague is history; the holder taking their own back is not.
        var previousHolder = liveHolder is not null
            && !CaseEditAuthority.IsHolder(previousHolderKind, liveHolder, request.Actor)
                ? liveHolder
                : null;

        var takeOverReason = previousHolder is not null
            ? await EfEditScopeStore.TakeOverHistoryReasonAsync(
                context, previousHolderKind, previousHolder, cancellationToken)
            : null;
        // A request to edit is addressed to one holder's session: a claim that changes the holder
        // ends it, and so does a claim after the lease it was asked against lapsed; only the
        // holder's own claim after an action that ended their lease rather than letting it lapse
        // leaves it standing. A Case save keeps the lease, so no claim follows it.
        var previousLeaseLapsed = workflow.EditLeaseHolder is not null && liveHolder is null;
        if (retainedRequest is { } standingRequest
            && (previousLeaseLapsed
                || request.Actor.Kind != ActorKind.Staff
                || !string.Equals(standingRequest.Holder, request.Actor.SubjectId, StringComparison.Ordinal)))
        {
            CaseMutationGuard.ClearRequest(workflow);
        }
        CaseMutationGuard.ClearLease(workflow);
        var (token, expiresAtUtc) = CaseMutationGuard.IssueLeaseToken(workflow, now);
        var tokenHash = workflow.EditLeaseTokenHash;
        workflow.EditLeaseRequestHash = requestHash;
        workflow.EditLeaseHolder = request.Actor.SubjectId;
        workflow.EditLeaseHolderKind = request.Actor.Kind.ToString();
        workflow.EditLeaseOperationKey = operationKey;
        workflow.EditLeaseGeneration = checked(workflow.EditLeaseGeneration + 1);
        AddLeaseOperation(
            context,
            workflow,
            request.Actor,
            operationKey,
            ClaimLeaseOperationKind,
            requestHash,
            now,
            workflow.Version,
            expiresAtUtc,
            tokenHash);
        if (takeOverReason is not null)
        {
            AddEvent(
                context, workflow, request.Actor, operationKey,
                takeOverReason, requestHash,
                CaseEditAuthority.LeaseTakenOverEventType, workflow.Version, workflow.Version,
                now, null, null);
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            request.CaseId,
            token,
            request.Actor.SubjectId,
            workflow.Version,
            expiresAtUtc)
        {
            Generation = workflow.EditLeaseGeneration
        };
    }

    /// <summary>
    /// Keeps the holder's own lease from lapsing while their editor stays open, and picks up a
    /// staff holder's lapsed lease nobody claimed since. An open page beats every minute for as
    /// long as it is open, and a heartbeat counts as telemetry, so this writes no
    /// <c>CaseEditLeaseOperations</c> row, no operation key,
    /// and no request hash, so <see cref="CaseWorkflowEntity.EditLeaseOperationKey"/> keeps the
    /// claim key that replays the lease. It asks for no expected version and answers the current
    /// one: system work moves the version under a lease without ending it, and the page catches
    /// up from that answer.
    /// </summary>
    public async Task<CaseEditLease> HeartbeatAsync(
        HeartbeatCaseEditLeaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        CaseMutationGuard.RequireNotArchived(workflow);

        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.RequireHeartbeat(workflow, request.Actor, request.LeaseToken, now);
        var expiresAtUtc = now + CaseEditAuthority.LeaseDuration;
        workflow.EditLeaseExpiresAtUtc = expiresAtUtc;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            request.CaseId,
            request.LeaseToken,
            request.Actor.SubjectId,
            workflow.Version,
            expiresAtUtc)
        {
            Generation = workflow.EditLeaseGeneration
        };
    }

    /// <summary>
    /// Hands the caller's own live lease back to a page they open, renewing it exactly as a
    /// heartbeat does so the page's first beat a minute later still finds it held. Like a
    /// heartbeat it writes no operation row and no history; a caller who holds no live lease
    /// gets null and nothing is written.
    /// </summary>
    public async Task<CaseEditLease?> ResumeAsync(
        ResumeCaseEditLeaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
            item => item.CaseId == request.CaseId,
            cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (workflow is null
            || workflow.ArchivedAtUtc is not null
            || !CaseEditAuthority.CanResume(
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                workflow.EditLeaseHolder,
                workflow.EditLeaseExpiresAtUtc,
                request.Actor,
                now)
            || RetainedLeaseToken(workflow) is not { } token)
        {
            return null;
        }

        var expiresAtUtc = now + CaseEditAuthority.LeaseDuration;
        workflow.EditLeaseExpiresAtUtc = expiresAtUtc;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            request.CaseId,
            token,
            request.Actor.SubjectId,
            workflow.Version,
            expiresAtUtc)
        {
            Generation = workflow.EditLeaseGeneration
        };
    }

    public async Task<CaseEditRequestRaised> RaiseRequestAsync(
        RaiseCaseEditRequestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        CaseMutationGuard.RequireNotArchived(workflow);
        CaseMutationGuard.RequireVersionUnderLease(workflow, request.ExpectedVersion);

        var now = timeProvider.GetUtcNow();
        var operationKey = request.OperationKey.Trim();
        var holderKind = CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind);
        var isLive = CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, now);
        var retained = CaseMutationGuard.RetainedRequest(workflow);

        // The caller's own request sent again answers its state: the lease it was handed, the
        // request still being asked, or the refusal. A withdrawn request, or one the holder has
        // moved on from, is asked afresh below.
        if (retained is not null
            && CaseEditAuthority.IsRequester(retained, request.Actor)
            && string.Equals(workflow.EditRequestOperationKey, operationKey, StringComparison.Ordinal))
        {
            if (retained.Answer == CaseEditRequestAnswer.Accepted
                && isLive
                && CaseEditAuthority.IsHolder(holderKind, workflow.EditLeaseHolder, request.Actor)
                && RetainedLeaseToken(workflow) is { } handedToken)
            {
                return new(CaseEditRequestOutcome.Accepted, retained, OwnLease(workflow, handedToken, request.Actor));
            }

            var stands = CaseEditAuthority.RequestStands(
                retained, holderKind, workflow.EditLeaseHolder, workflow.EditLeaseExpiresAtUtc, now);
            if (retained.Answer is null && stands)
            {
                return new(CaseEditRequestOutcome.Pending, retained, null);
            }
            if (retained.Answer == CaseEditRequestAnswer.Declined && stands)
            {
                throw new CaseEditRequestRefusedException(
                    request.CaseId, workflow.Version, CaseEditRequestRefusal.Declined);
            }
        }

        if (!isLive)
        {
            return new(CaseEditRequestOutcome.Free, null, null);
        }
        if (CaseEditAuthority.IsHolder(holderKind, workflow.EditLeaseHolder, request.Actor))
        {
            return new(
                CaseEditRequestOutcome.Held,
                null,
                RetainedLeaseToken(workflow) is { } ownToken ? OwnLease(workflow, ownToken, request.Actor) : null);
        }
        if (holderKind == ActorKind.Automation)
        {
            return new(CaseEditRequestOutcome.AutomationHeld, null, null);
        }
        if (!CaseEditAuthority.CanRequest(
                holderKind, workflow.EditLeaseHolder, workflow.EditLeaseExpiresAtUtc, request.Actor, now))
        {
            throw new CaseEditLeaseConflictException(request.CaseId, workflow.Version);
        }
        // One request stands per Case: another editor's request is refused while the holder is
        // still being asked; one the holder never answered gives way to the next.
        if (retained is not null
            && !CaseEditAuthority.IsRequester(retained, request.Actor)
            && CaseEditAuthority.IsRequestPending(retained.RequestedAtUtc, retained.Answer, now)
            && CaseEditAuthority.RequestStands(
                retained, holderKind, workflow.EditLeaseHolder, workflow.EditLeaseExpiresAtUtc, now))
        {
            throw new CaseEditRequestRefusedException(
                request.CaseId, workflow.Version, CaseEditRequestRefusal.AlreadyAsked);
        }

        // The hand-over is history under the request's own key, which a Case holds once.
        if (await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
                item => item.CaseId == request.CaseId && item.OperationKey == operationKey,
                cancellationToken))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        workflow.EditRequestId = Guid.NewGuid();
        workflow.EditRequesterKind = request.Actor.Kind.ToString();
        workflow.EditRequester = request.Actor.SubjectId;
        workflow.EditRequestHolder = workflow.EditLeaseHolder;
        workflow.EditRequestOperationKey = operationKey;
        workflow.EditRequestedAtUtc = now;
        workflow.EditRequestAnswer = null;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(CaseEditRequestOutcome.Pending, CaseMutationGuard.RetainedRequest(workflow), null);
    }

    public async Task AnswerRequestAsync(
        AnswerCaseEditRequestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        CaseMutationGuard.RequireNotArchived(workflow);

        var now = timeProvider.GetUtcNow();
        var retained = CaseMutationGuard.RetainedRequest(workflow);
        if (retained is null || retained.Id != request.RequestId || retained.Answer is not null)
        {
            throw new CaseEditLeaseExpiredException(request.CaseId, workflow.Version);
        }

        if (request.Answer == CaseEditRequestAnswer.Withdrawn)
        {
            if (!CaseEditAuthority.IsRequester(retained, request.Actor))
            {
                throw new CaseEditLeaseConflictException(request.CaseId, workflow.Version);
            }
            workflow.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Withdrawn);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        // The holder answers with their own lease, from any of their windows; a holder whose lease
        // lapsed with nobody claiming since still carries on, as for any write.
        CaseMutationGuard.RequireLease(
            workflow, request.Actor, request.LeaseToken ?? string.Empty, now);
        var holderKind = CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind);
        if (!CaseEditAuthority.CanAnswer(retained, holderKind, workflow.EditLeaseHolder, request.Actor))
        {
            throw new CaseEditLeaseExpiredException(request.CaseId, workflow.Version);
        }

        if (request.Answer == CaseEditRequestAnswer.Declined)
        {
            workflow.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Declined);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        // Accept hands the lease over in this one transaction: the holder's session ends, the
        // requester holds a new token under the request's own key, and the hand-over is history
        // under the takeover event type.
        var requesterKind = retained.RequesterKind
            ?? throw new InvalidDataException("The retained edit request has no requester kind.");
        var requester = await EfEditScopeStore.ResolveHolderAsync(
            context, requesterKind, retained.Requester, cancellationToken);
        var requestOperationKey = workflow.EditRequestOperationKey
            ?? throw new InvalidDataException("The retained edit request has no operation key.");
        var requestHash = Hash(JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            OperationKind = "hand-over",
            CaseId = request.CaseId,
            RequestId = retained.Id,
            RequesterKind = requesterKind.ToString(),
            Requester = retained.Requester,
            Holder = request.Actor.SubjectId
        }));
        CaseMutationGuard.ClearLease(workflow);
        CaseMutationGuard.IssueLeaseToken(workflow, now);
        workflow.EditLeaseRequestHash = requestHash;
        workflow.EditLeaseHolder = retained.Requester;
        workflow.EditLeaseHolderKind = requesterKind.ToString();
        workflow.EditLeaseOperationKey = requestOperationKey;
        workflow.EditLeaseGeneration = checked(workflow.EditLeaseGeneration + 1);
        workflow.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Accepted);
        AddEvent(
            context, workflow, request.Actor, requestOperationKey,
            requester.HandOverHistoryReason, requestHash,
            CaseEditAuthority.LeaseTakenOverEventType, workflow.Version, workflow.Version,
            now, null, null);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<CaseEditRequestView> ReadRequestAsync(
        Guid caseId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{caseId}' was not found.");
        var now = timeProvider.GetUtcNow();
        var holderKind = CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind);
        var isLive = CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, now);
        var request = CaseMutationGuard.RetainedRequest(workflow);
        var pending = request is not null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now);
        var ownLease = isLive
            && CaseEditAuthority.IsHolder(holderKind, workflow.EditLeaseHolder, actor)
            && RetainedLeaseToken(workflow) is { } token
                ? OwnLease(workflow, token, actor)
                : null;
        var stamp = Hash(JsonSerializer.Serialize(new
        {
            HolderKind = holderKind?.ToString(),
            Holder = isLive ? workflow.EditLeaseHolder : null,
            Generation = workflow.EditLeaseGeneration,
            RequestId = request?.Id,
            Answer = request?.Answer?.ToString(),
            Pending = pending
        }));
        return new(
            stamp,
            workflow.Version,
            isLive ? holderKind : null,
            isLive ? workflow.EditLeaseHolder : null,
            isLive,
            request,
            pending,
            ownLease);
    }

    private static CaseEditLease OwnLease(CaseWorkflowEntity workflow, string token, ActionActor actor) =>
        new(
            workflow.CaseId,
            token,
            actor.SubjectId,
            workflow.Version,
            workflow.EditLeaseExpiresAtUtc
                ?? throw new InvalidDataException("A retained lease has no expiry."))
        {
            Generation = workflow.EditLeaseGeneration
        };

    public async Task ReleaseAsync(
        ReleaseCaseEditLeaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId,
                cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);

        var operationKey = request.OperationKey.Trim();
        var requestHash = LeaseOperationRequestHash(
            ReleaseLeaseOperationKind,
            request.CaseId,
            expectedVersion: null,
            request.Actor,
            operationKey,
            request.LeaseToken);
        var replay = await FindLeaseOperationAsync(
            context,
            request.CaseId,
            operationKey,
            cancellationToken);
        if (replay is not null)
        {
            EnsureLeaseReplay(
                replay,
                ReleaseLeaseOperationKind,
                requestHash,
                request.CaseId,
                operationKey);
            return;
        }

        CaseMutationGuard.RequireNotArchived(workflow);
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.LeaseToken, now);
        var resultVersion = workflow.Version;
        CaseMutationGuard.ClearLease(workflow);
        CaseMutationGuard.ClearRequest(workflow);
        AddLeaseOperation(
            context,
            workflow,
            request.Actor,
            operationKey,
            ReleaseLeaseOperationKind,
            requestHash,
            now,
            resultVersion,
            resultExpiresAtUtc: null,
            resultTokenHash: null);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Stop's release of every Case lease and edit scope Automation holds, live or lapsed, on the
    /// caller's context inside the caller's transaction (<see cref="EfAutomationSwitchStore"/>);
    /// the caller saves and commits.
    /// </summary>
    internal static async Task<AutomationLeasesReleased> ReleaseAutomationLeasesAsync(
        PegasusDbContext context,
        CancellationToken cancellationToken)
    {
        var automation = nameof(ActorKind.Automation);
        var caseIds = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.EditLeaseHolderKind == automation)
            .OrderBy(item => item.CaseId)
            .Select(item => item.CaseId)
            .ToListAsync(cancellationToken);
        // Each Case's workflow lock, in Case order, as every other lease write takes it.
        foreach (var caseId in caseIds)
        {
            await AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        }

        var workflows = await context.CaseWorkflows
            .Where(item => caseIds.Contains(item.CaseId) && item.EditLeaseHolderKind == automation)
            .ToListAsync(cancellationToken);
        foreach (var workflow in workflows)
        {
            CaseMutationGuard.ClearLease(workflow);
            CaseMutationGuard.ClearRequest(workflow);
        }

        var scopes = await EfEditScopeStore.ClearForHolderKindAsync(
            context,
            ActorKind.Automation,
            cancellationToken);
        return new(workflows.Select(item => item.CaseId).ToArray(), scopes);
    }

    public Task<CaseWorkflowRecord> StartWorkAsync(
        CaseMutationRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, $"state_{CaseLifecycleState.ReportPreparation}", (context, workflow, now) =>
        {
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            return Task.CompletedTask;
        },
        cancellationToken,
        nameof(CaseLifecycleState.ReportPreparation),
        refuse: workflow => CaseLifecycleRules.RequireCanStartCaseWork(StateOf(workflow), workflow.AssignedEngineerId),
        refuseAsync: RequireAssignedEngineerEligibleAsync);

    /// <summary>
    /// The assigned Engineer's eligibility, read inside the command's own transaction
    /// after the state refusal. A Case with no Engineer has nobody to check.
    /// </summary>
    private static async Task RequireAssignedEngineerEligibleAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, CancellationToken cancellationToken)
    {
        if (workflow.AssignedEngineerId is { } engineerId)
        {
            CaseEngineerEligibilityPolicy.Require(
                await EfCaseEngineerEligibility.ReadAsync(context, engineerId, cancellationToken));
        }
    }

    public Task<CaseWorkflowRecord> HoldAsync(PutCaseOnHoldRequest request, CancellationToken cancellationToken) =>
        MutateAsync(request, CaseHeldEventType, (context, workflow, now) =>
        {
            PlaceHold(workflow, now, request.ReviewOn, request.Reason.Trim());
            return Task.CompletedTask;
        }, cancellationToken, refuse: workflow => CaseLifecycleRules.RequireCanBeHeld(StateOf(workflow)));

    /// <summary>The event every hold records, placed by staff or automatically.</summary>
    private const string CaseHeldEventType = "case_held";

    /// <summary>
    /// Puts the Case on hold from the state it is in, keeping that state to
    /// return to and a Not ready Case's chase where it stood: the one body
    /// Place on Hold and the automatic hold for the repair invoice share. The
    /// caller has asked whether the Case may be held and records the event.
    /// </summary>
    private static void PlaceHold(CaseWorkflowEntity workflow, DateTimeOffset now, DateOnly? reviewOn, string reason)
    {
        workflow.PreHoldState = workflow.State;
        workflow.HeldAtUtc = now;
        workflow.HoldReviewOn = reviewOn;
        workflow.HoldReason = reason;
        // Only the automatic hold sets the mark, so one an earlier hold left
        // never lets a file release this one.
        workflow.HoldAwaitsRepairInvoice = false;
        var due = workflow.DueWork;
        if (workflow.State == nameof(CaseLifecycleState.NotReady))
        {
            if (due is null
                || due.State != nameof(CaseDueWorkState.Scheduled)
                || due.NextChaseAtUtc is null)
            {
                throw new InvalidOperationException(
                    "A Not ready case must have scheduled due work before it can be held.");
            }

            due.State = nameof(CaseDueWorkState.Held);
            due.HeldAtUtc = now;
            due.RemainingChaseIntervalTicks =
                CaseChaseSchedule.RemainingInterval(due.NextChaseAtUtc.Value, now).Ticks;
            due.NextChaseAtUtc = null;
            due.Version++;
        }

        workflow.State = nameof(CaseLifecycleState.Held);
    }

    public Task<CaseWorkflowRecord> ReleaseHoldAsync(CaseMutationRequest request, CancellationToken cancellationToken) =>
        MutateAsync(request, "case_hold_released", async (context, workflow, now) =>
        {
            var previousState = LiftHold(workflow, now);
            // Readiness is not applied to a held Case, so what was filed or
            // recorded while it was held is applied now: the Case moves on as
            // a Not ready Case would have. The release's own line shows the
            // move; a garage Audit's move is a line of its own, after it, in
            // the words the sweep uses.
            if (previousState == CaseLifecycleState.NotReady && !CaseGarage.Applies(workflow.Case))
            {
                await CaseInstructionCompleteness.MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken);
            }

            // A storage failure does not move a held Case, so one held from
            // Review that nobody is working on waits for its storage now.
            await CaseInstructionCompleteness.ReturnUnstoredFromReviewAsync(
                context, workflow, now, cancellationToken);
        },
        cancellationToken,
        refuse: workflow => CaseLifecycleRules.RequireCanBeReleased(StateOf(workflow)),
        afterEvent: (context, workflow, now) =>
            EndGarageWaitAsync(context, workflow, request.Actor, null, now, cancellationToken));

    /// <summary>
    /// Takes the Case off hold, back to the state it was held from, with a
    /// Not ready Case's chase resumed where it stood and every hold column
    /// cleared: the one body Release Hold and a confirmed Repair invoice's
    /// release of the automatic hold share. Returns the state it returned to.
    /// </summary>
    private static CaseLifecycleState LiftHold(CaseWorkflowEntity workflow, DateTimeOffset now)
    {
        if (!Enum.TryParse<CaseLifecycleState>(workflow.PreHoldState, out var previousState)
            || previousState is not (
                CaseLifecycleState.NotReady
                or CaseLifecycleState.Review
                or CaseLifecycleState.ReportPreparation
                or CaseLifecycleState.ReportSent))
        {
            throw new InvalidOperationException(
                "The case hold does not retain a valid previous lifecycle state.");
        }

        var due = workflow.DueWork;
        if (previousState == CaseLifecycleState.NotReady)
        {
            if (due is null
                || due.State != nameof(CaseDueWorkState.Held)
                || due.HeldAtUtc is null
                || due.RemainingChaseIntervalTicks is not { } remainingTicks
                || remainingTicks < 0)
            {
                throw new InvalidOperationException(
                    "The held case does not retain a valid chase interval.");
            }

            due.State = nameof(CaseDueWorkState.Scheduled);
            due.NextChaseAtUtc =
                CaseChaseSchedule.ResumeAt(now, TimeSpan.FromTicks(remainingTicks));
            due.HeldAtUtc = null;
            due.RemainingChaseIntervalTicks = null;
            due.Version++;
        }
        else if (due?.State == nameof(CaseDueWorkState.Held))
        {
            throw new InvalidOperationException(
                "Held due work is inconsistent with the retained lifecycle state.");
        }

        workflow.State = previousState.ToString();
        workflow.PreHoldState = null;
        workflow.HeldAtUtc = null;
        workflow.HoldReviewOn = null;
        workflow.HoldReason = null;
        workflow.HoldAwaitsRepairInvoice = false;
        return previousState;
    }

    public Task<CaseWorkflowRecord> ReturnToReviewAsync(ReturnCaseToReviewRequest request, CancellationToken cancellationToken) =>
        MutateAsync(request, "case_returned_to_review", async (context, workflow, now) =>
        {
            await RecordPastNotReadyAsync(context, workflow, entersReview: true, cancellationToken);
            workflow.State = nameof(CaseLifecycleState.Review);
            CaseChaseState.Stop(workflow);
        }, cancellationToken, refuse: workflow => CaseLifecycleRules.RequireCanReturnToReview(StateOf(workflow)));

    /// <summary>
    /// The Case's stored readiness facts, read inside this transaction before
    /// anything is written. A caller cannot present its own answer, so a
    /// forged or merely stale posted value cannot open Review.
    /// </summary>
    private static Task<CaseReadinessFacts> StoredReadinessAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        CaseReadinessReads.Facts(context, context.CaseWorkflows.Where(item => item.CaseId == caseId))
            .SingleAsync(cancellationToken);

    /// <summary>
    /// Staff take the Case to a stage past Not ready, so it is recorded as
    /// having been there. Review is refused while something holds the Case
    /// from it; the other stages ask nothing.
    /// </summary>
    private static async Task RecordPastNotReadyAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, bool entersReview, CancellationToken cancellationToken)
    {
        var facts = await StoredReadinessAsync(context, workflow.CaseId, cancellationToken);
        if (entersReview)
        {
            CaseLifecycleRules.RequireReviewReadiness(facts, entersReview: true);
        }

        var snapshot = await context.CaseDataSnapshots
            .SingleOrDefaultAsync(item => item.WorkId == workflow.CaseId, cancellationToken);
        if (snapshot is not null)
        {
            CaseInstructionCompleteness.Record(snapshot, CaseReadiness.Evaluate(facts), pastNotReady: true);
        }
    }

    private static async Task MarkReportStaleIfEffectiveSignatoryChangedAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid? beforeAssignedEngineerId,
        Guid? beforeSignOffEngineerId,
        IReadOnlyList<SignOffEngineerProfile> profiles,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var before = CaseSignOffEngineerResolver.Resolve(
            beforeSignOffEngineerId,
            beforeAssignedEngineerId,
            profiles)?.StaffId;
        var after = CaseSignOffEngineerResolver.Resolve(
            workflow.SignOffEngineerId,
            workflow.AssignedEngineerId,
            profiles)?.StaffId;
        var freshness = CaseReportFreshness.ClassifySignatory(before, after);
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context,
                workflow.CaseId,
                freshness.ReasonCode!,
                now,
                cancellationToken);
        }
    }

    public async Task<CaseEngineerAssignment> AssignEngineerAsync(
        AssignCaseEngineerRequest request,
        CaseLifecycleState targetState,
        CancellationToken cancellationToken)
    {
        var replayed = false;
        var assigned = await MutateAsync(request, $"state_{targetState}", async (context, workflow, now) =>
        {
            // The Review gate guards entry to With Engineer; a With Engineer
            // Case handed to another Engineer or to Unassigned (#1213) has
            // already passed it.
            if (workflow.State != nameof(CaseLifecycleState.ReportPreparation))
            {
                CaseLifecycleRules.RequireReviewReadiness(
                    await StoredReadinessAsync(context, workflow.CaseId, cancellationToken), entersReview: false);
            }

            var beforeAssignedEngineerId = workflow.AssignedEngineerId;
            var beforeSignOffEngineerId = workflow.SignOffEngineerId;
            // The Sign-off Engineer this hand-off resolves to, from the profiles read
            // once here and used again below for the staleness of the report.
            var profiles = await EfStaffAccountQueries.ListSignOffEngineersAsync(context, cancellationToken);
            workflow.AssignedEngineerId = request.EngineerId;
            workflow.SignOffEngineerId = CaseSignOffEngineerResolver.Resolve(
                beforeSignOffEngineerId,
                request.EngineerId,
                profiles)?.StaffId;
            workflow.State = targetState.ToString();
            await MarkReportStaleIfEffectiveSignatoryChangedAsync(
                context,
                workflow,
                beforeAssignedEngineerId,
                beforeSignOffEngineerId,
                profiles,
                now,
                cancellationToken);
        },
        cancellationToken,
        targetState.ToString(),
        refuse: workflow => CaseLifecycleRules.RequireCanBeAssigned(StateOf(workflow)),
        refuseAsync: async (context, workflow, token) =>
        {
            if (request.EngineerId is { } engineerId)
            {
                CaseEngineerEligibilityPolicy.Require(
                    await EfCaseEngineerEligibility.ReadAsync(context, engineerId, token));
            }
        },
        onReplay: () => replayed = true);
        return new(assigned, replayed);
    }

    public Task<CaseWorkflowRecord> RecordReportApprovalAsync(
        RecordCaseReportApprovalRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, "case_report_approved", async (context, workflow, now) =>
        {
            // The current work's report is approved from Report preparation.
            // The Inspection report of a Case that has its Audit is approved on
            // its own work, whatever the Case's state (operator, 1 October 2026).
            // The Primary selector resolves the current work once; the id serves
            // both the past-work test and the generation check below.
            var selectedCurrentWorkId = request.Work == CaseWorkSelector.Primary
                ? await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken)
                : (Guid?)null;
            var pastWork = selectedCurrentWorkId is { } currentId
                ? await PastWorkAsync(context, workflow.CaseId, currentId, cancellationToken)
                : null;
            if (pastWork is null && workflow.State != nameof(CaseLifecycleState.ReportPreparation))
            {
                throw new InvalidOperationException(
                    "A report can be approved only while Report preparation is active.");
            }

            var approval = request.Approval;
            // A generated report is approved on the work it was made for.
            var approvedSha256 = approval.ArtifactSha256.ToLowerInvariant();
            var workId = pastWork?.Id
                ?? selectedCurrentWorkId
                ?? await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
            // A document still on its way to Box carries its hash on its
            // version until the settle pass writes it on the artifact row.
            if (await (
                    from artifact in context.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                    join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                        on artifact.GenerationId equals generation.Id
                    join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                        on artifact.VersionId equals version.Id into versions
                    from version in versions.DefaultIfEmpty()
                    where generation.CaseId == workflow.CaseId
                        && (artifact.Sha256 ?? version.Sha256) == approvedSha256
                        && generation.WorkId != workId
                    select artifact.Id)
                .AnyAsync(cancellationToken))
            {
                throw new InvalidOperationException("The case report generation is unavailable.");
            }

            var entity = new CaseReportApprovalEntity
            {
                Id = approval.ApprovalId,
                CaseId = workflow.CaseId,
                ArtifactIdentity = approval.ArtifactIdentity,
                ArtifactSha256 = approval.ArtifactSha256.ToLowerInvariant(),
                ApprovedByKind = request.Actor.Kind.ToString(),
                ApprovedBySubjectId = request.Actor.SubjectId,
                ApprovedByRolesJson = RolesJson(request.Actor),
                ApprovedAtUtc = now
            };
            context.CaseReportApprovals.Add(entity);
            if (pastWork is null)
            {
                workflow.ReportApprovalId = approval.ApprovalId;
                workflow.ReportApproval = entity;
            }
            else
            {
                pastWork.ReportApprovalId = approval.ApprovalId;
                pastWork.ReportApproval = entity;
            }
        },
        cancellationToken,
        refuse: workflow => CaseLifecycleRules.RequireCanApproveReport(request.Work, StateOf(workflow)));

    public Task<LinkReportEvidenceResult> LinkReportEvidenceAsync(
        LinkReportEvidenceRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkReportEvidenceOnceAsync(request, token),
            cancellationToken);

    public async Task<MarkReportSentResult> MarkReportSentAsync(
        MarkReportSentRequest request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CaseTaskRecord> tasksCreated = [];
        var workId = Guid.Empty;
        var declarationId = StableDeclarationId(request.CaseId, request.OperationKey);
        var evidenceLinked = false;
        var replacementBound = false;
        Guid? linkedEvidenceId = null;
        string? markedMailboxAddress = null;
        var result = await MutateOnceAsync(
            request,
            "report_sent_declared",
            async (context, workflow, now) =>
            {
                if (StateOf(workflow) != CaseLifecycleState.ReportPreparation)
                {
                    throw new InvalidOperationException("Mark report sent is available only With Engineer.");
                }
                if (workflow.AssignedEngineerId is not { } engineerId || engineerId == Guid.Empty)
                {
                    throw new InvalidOperationException("Report preparation requires an assigned Engineer.");
                }

                var currentWorkId = await CaseWorkScope.CurrentIdAsync(context, request.CaseId, cancellationToken);
                var work = request.Work == CaseWorkSelector.Primary
                    ? await PastWorkAsync(context, request.CaseId, currentWorkId, cancellationToken)
                    : null;
                workId = work?.Id ?? currentWorkId;
                await RequireMarkGenerationAsync(context, request.CaseId, workId, request.GenerationId, cancellationToken);
                if (await context.Set<CaseDeclaredReportSendEntity>().AnyAsync(
                        item => item.WorkId == workId && item.UndoneAtUtc == null,
                        cancellationToken)
                    || (work is null ? workflow.ReportSentEvidenceId : work.ReportSentEvidenceId) is not null)
                {
                    throw new InvalidOperationException("This report is already marked sent.");
                }

                var mailbox = request.Channel == ReportSendChannel.Email
                    ? await context.Set<ApprovedMailboxEntity>().SingleOrDefaultAsync(
                        item => item.Id == request.MailboxId
                            && item.AllowOutgoing
                            && item.ActivatedAtUtc != null
                            && item.MailboxGeneration > 0
                            && item.MailboxIdentity != null
                            && item.SentFolderIdentity != null,
                        cancellationToken)
                    : null;
                if (request.Channel == ReportSendChannel.Email
                    && (mailbox is null || string.IsNullOrWhiteSpace(mailbox.MailboxIdentity)))
                {
                    throw new InvalidOperationException("A From mailbox is required.");
                }

                List<Guid> matches = mailbox is null
                    ? []
                    : await MatchingReportEvidenceAsync(context, request.CaseId, workId, request.GenerationId, mailbox, cancellationToken);
                var selectedEvidenceId = request.EvidenceId ?? (matches.Count == 1 ? matches[0] : null);
                if (matches.Count > 1 && selectedEvidenceId is null)
                {
                    throw new InvalidOperationException("Choose the detected e-mail.");
                }
                if (selectedEvidenceId is { } evidenceId)
                {
                    if (!matches.Contains(evidenceId))
                    {
                        throw new InvalidOperationException("That e-mail is no longer available for this report.");
                    }
                    var evaluation = await EvaluateReportEvidenceLinkAsync(
                        context, workflow, work, evidenceId, now, cancellationToken);
                    if (evaluation.Evidence is null)
                    {
                        throw new InvalidOperationException("That e-mail is no longer available for this report.");
                    }
                    ApplyReportEvidenceLink(workflow, work, evaluation.Evidence, request.Actor, now);
                    evidenceLinked = true;
                    linkedEvidenceId = evidenceId;
                    replacementBound = await BindReplacementDeclarationAsync(
                        context, workId, request.GenerationId, evaluation.Evidence, cancellationToken);
                    replacementBound = await BindPairedReplacementsAsync(
                            context, request.CaseId, evaluation.Evidence, cancellationToken)
                        || replacementBound;
                }
                else
                {
                    var declaration = new CaseDeclaredReportSendEntity
                    {
                        Id = declarationId,
                        WorkId = workId,
                        Channel = request.Channel.ToString(),
                        MailboxId = mailbox?.Id,
                        MailboxAddress = mailbox?.Address,
                        MarkedAtUtc = now,
                        MarkedByKind = request.Actor.Kind.ToString(),
                        MarkedBySubjectId = request.Actor.SubjectId,
                        MarkedViaConnector = request.Actor.ViaConnector,
                        CreditedEngineerId = engineerId,
                        GenerationId = request.GenerationId
                    };
                    markedMailboxAddress = mailbox?.Address;
                    context.Set<CaseDeclaredReportSendEntity>().Add(declaration);
                    if (work is null)
                    {
                        workflow.IsUrgent = false;
                        workflow.State = nameof(CaseLifecycleState.ReportSent);
                        workflow.StateEnteredAtUtc = now;
                    }
                }
            },
            cancellationToken,
            afterEvent: async (context, workflow, now) =>
            {
                var operationKey = request.OperationKey.Trim();
                if (evidenceLinked && !replacementBound)
                {
                    var send = await ReportSentAfterSendTasks.SendOfSentEvidenceAsync(
                        context, request.CaseId, linkedEvidenceId!.Value, cancellationToken);
                    tasksCreated = await ReportSentAfterSendTasks.AddAsync(
                        context, workflow, send, linkedEvidenceId.Value,
                        operationKey, request.Actor, now, cancellationToken);
                }
                else if (!evidenceLinked && workId != Guid.Empty)
                {
                    tasksCreated = await ReportSentAfterSendTasks.AddDeclaredAsync(
                        context, workflow, declarationId, request.AfterSendTasks,
                        operationKey, request.Actor, now, cancellationToken);
                }

                // Each after-send task moves the Case version on past the
                // event's own; a retry answers with the version this call
                // committed, so the outcome records it beside the snapshot.
                var markEvent = context.CaseWorkflowEvents.Local.Single(item =>
                    item.CaseId == request.CaseId && item.OperationKey == operationKey);
                var outcome = System.Text.Json.Nodes.JsonNode.Parse(
                        markEvent.ResultJson ?? throw new InvalidDataException("The report-sent event has no state snapshot."))!
                    .AsObject();
                outcome[nameof(ReportMarkHistoryOutcome.CommittedVersion)] = workflow.Version;
                markEvent.ResultJson = outcome.ToJsonString();
            },
            refuse: workflow => CaseMutationGuard.RequireNotArchived(workflow),
            eventTypeSelector: _ => evidenceLinked ? "report_evidence_linked" : "report_sent_declared",
            eventReasonSelector: _ => evidenceLinked
                ? request.Reason.Trim()
                : request.Channel == ReportSendChannel.WhatsApp
                    ? "Report marked sent by WhatsApp."
                    : $"Report marked sent from {markedMailboxAddress}.",
            eventAfterJsonSelector: (_, afterJson) => JsonSerializer.Serialize(new
            {
                Workflow = JsonSerializer.Deserialize<JsonElement>(
                    afterJson ?? throw new InvalidDataException("The report-sent event has no state snapshot.")),
                WorkId = workId,
                DeclarationId = evidenceLinked ? (Guid?)null : declarationId,
                EvidenceId = linkedEvidenceId,
                Channel = request.Channel,
                MailboxAddress = markedMailboxAddress,
                GenerationId = request.GenerationId
            }));

        if (workId == Guid.Empty)
        {
            await using var read = await contextFactory.CreateDbContextAsync(cancellationToken);
            var replayEvent = await read.CaseWorkflowEvents.AsNoTracking().SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey.Trim(),
                cancellationToken);
            if (replayEvent is not null && IsReportMarkEvent(replayEvent))
            {
                var replayOutcome = JsonSerializer.Deserialize<ReportMarkHistoryOutcome>(
                    replayEvent.ResultJson ?? throw new InvalidDataException("The report-sent event has no state snapshot."))
                    ?? throw new InvalidDataException("The report-sent event has no outcome.");
                workId = replayOutcome.WorkId;
                declarationId = replayOutcome.DeclarationId ?? Guid.Empty;
                linkedEvidenceId = replayOutcome.EvidenceId;
                evidenceLinked = replayOutcome.EvidenceId is not null;
                markedMailboxAddress = replayOutcome.MailboxAddress;
            }

            if (!evidenceLinked && declarationId != Guid.Empty)
            {
                var declaration = await read.Set<CaseDeclaredReportSendEntity>().AsNoTracking().SingleOrDefaultAsync(
                    item => item.Id == declarationId,
                    cancellationToken);
                if (declaration is null)
                {
                    declarationId = Guid.Empty;
                }
                else
                {
                    markedMailboxAddress = declaration.MailboxAddress;
                }
            }
        }
        return new(
            result,
            evidenceLinked || request.EvidenceId is not null ? Guid.Empty : declarationId,
            tasksCreated,
            request.Channel,
            markedMailboxAddress)
        {
            GenerationId = request.GenerationId
        };
    }

    public async Task<MarkReportSentResult?> FindMarkReportSentReplayAsync(
        MarkReportSentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var operationKey = request.OperationKey.Trim();
        if (await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                item => item.CaseId == request.CaseId && item.OperationKey == operationKey,
                cancellationToken))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        var replay = await context.CaseWorkflowEvents.AsNoTracking().SingleOrDefaultAsync(
            item => item.CaseId == request.CaseId && item.OperationKey == operationKey,
            cancellationToken);
        if (replay is null)
        {
            return null;
        }
        if (!IsReportMarkEvent(replay))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        var outcome = JsonSerializer.Deserialize<ReportMarkHistoryOutcome>(
            replay.ResultJson ?? throw new InvalidDataException("The report-sent event has no state snapshot."))
            ?? throw new InvalidDataException("The report-sent event has no outcome.");
        var replayRequest = (request.GenerationId == Guid.Empty
            ? request with { GenerationId = outcome.GenerationId }
            : request) with { EditLeaseToken = string.Empty };
        var replayHash = Hash(
            $"{replayRequest.GetType().FullName}|{JsonSerializer.Serialize(replayRequest, replayRequest.GetType())}|");
        if (!HashesMatch(replay.RequestHash, replayHash))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        var workflow = await WorkflowQuery(context, tracking: false)
            .SingleAsync(item => item.CaseId == request.CaseId, cancellationToken);
        return new(
            RestoreReportMarkWorkflow(Map(workflow), outcome),
            outcome.DeclarationId ?? Guid.Empty,
            [],
            outcome.Channel ?? request.Channel,
            outcome.MailboxAddress)
        {
            GenerationId = outcome.GenerationId
        };
    }

    private static bool IsReportMarkEvent(CaseWorkflowEventEntity replay)
    {
        if (string.Equals(replay.EventType, "report_sent_declared", StringComparison.Ordinal))
        {
            return true;
        }
        if (!string.Equals(replay.EventType, "report_evidence_linked", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(replay.ResultJson))
        {
            return false;
        }

        try
        {
            using var result = JsonDocument.Parse(replay.ResultJson);
            return result.RootElement.ValueKind == JsonValueKind.Object
                && result.RootElement.TryGetProperty(nameof(ReportMarkHistoryOutcome.WorkId), out _)
                && result.RootElement.TryGetProperty(nameof(ReportMarkHistoryOutcome.GenerationId), out _)
                && result.RootElement.TryGetProperty(nameof(ReportMarkHistoryOutcome.Channel), out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The workflow as the original mark answered: its state from the event's
    /// snapshot and the version the call committed, after any after-send
    /// tasks moved it on.
    /// </summary>
    private static CaseWorkflowRecord RestoreReportMarkWorkflow(
        CaseWorkflowRecord workflow,
        ReportMarkHistoryOutcome outcome)
    {
        var state = Enum.Parse<CaseLifecycleState>(
            outcome.Workflow.GetProperty(nameof(CaseWorkflowHistoryValue.State)).GetString()!,
            ignoreCase: false);
        var version = outcome.CommittedVersion
            ?? outcome.Workflow.GetProperty(nameof(CaseWorkflowHistoryValue.Version)).GetInt64();
        return workflow with { State = state, Version = version };
    }

    private sealed record ReportMarkHistoryOutcome(
        JsonElement Workflow,
        Guid WorkId,
        Guid? DeclarationId,
        Guid? EvidenceId,
        ReportSendChannel? Channel,
        string? MailboxAddress,
        Guid GenerationId,
        long? CommittedVersion = null);

    private static async Task RequireMarkGenerationAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        Guid generationId,
        CancellationToken cancellationToken)
    {
        // The report is marked as it is sent: in Box, or recorded on its way
        // there with Pegasus's own copy (CaseReportDeliveryPolicy.IsDeliverable).
        var deliverableGenerationId = await (
                from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                join artifact in context.Set<GeneratedCaseArtifactEntity>().AsNoTracking()
                    on generation.Id equals artifact.GenerationId
                join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                    on artifact.VersionId equals version.Id
                where generation.Id == generationId
                    && generation.CaseId == caseId
                    && generation.WorkId == workId
                    && generation.State != nameof(CaseReportGenerationState.Stale)
                    && generation.SupersededById == null
                    && !generation.IsInitial
                    && artifact.Kind == nameof(CaseReportArtifactKind.AssessmentReport)
                    && ((artifact.State == nameof(CaseReportArtifactStatus.Confirmed)
                            && artifact.Sha256 == version.Sha256
                            && version.CustodyStatus == DocumentCustodyStatus.Confirmed)
                        || (artifact.State == nameof(CaseReportArtifactStatus.Pending)
                            && (version.CustodyStatus == DocumentCustodyStatus.Confirmed
                                || (version.CustodyStatus == DocumentCustodyStatus.Pending
                                    && version.PendingContentStorageKey != null))))
                orderby generation.GeneratedAtUtc descending, generation.Id descending
                select generation.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (deliverableGenerationId != generationId)
        {
            throw new InvalidOperationException("Generate and confirm the report before marking it sent.");
        }
    }

    private static Task<List<Guid>> MatchingReportEvidenceAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        Guid generationId,
        ApprovedMailboxEntity mailbox,
        CancellationToken cancellationToken) =>
        (from evidence in context.CaseReportSentEvidence.AsNoTracking()
         join operation in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
             on evidence.ImmutableItemIdentity equals operation.ObservedSentImmutableMessageId
         join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
             on generationId equals generation.Id
         where generation.CaseId == caseId
             && generation.WorkId == workId
             && (evidence.CaseId == null || evidence.CaseId == caseId)
             && evidence.MailboxIdentity == mailbox.Address
             && operation.Purpose == StaffMailPurpose.CaseReport
             && operation.State == StaffMailState.Sent
             && operation.MailboxId == mailbox.Id
             && (operation.ContextId == generationId || operation.SecondContextId == generationId)
         orderby evidence.SentAtUtc, evidence.Id
         select evidence.Id)
        .Distinct()
        .ToListAsync(cancellationToken);

    private static Guid StableDeclarationId(Guid caseId, string operationKey)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"declared-report-sent:{caseId:N}:{operationKey.Trim()}"), hash);
        return new Guid(hash[..16]);
    }

    // The created tasks are the attempt's own, so a retry never answers with
    // the tasks of an attempt that rolled back.
    private async Task<LinkReportEvidenceResult> LinkReportEvidenceOnceAsync(
        LinkReportEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CaseTaskRecord> tasksCreated = [];
        var replacementBound = false;
        var linked = await MutateOnceAsync(request, "report_evidence_linked", async (context, workflow, now) =>
        {
            var pastWork = await PastWorkAsync(context, workflow.CaseId, request.Work, cancellationToken);
            var evaluation = await EvaluateReportEvidenceLinkAsync(
                context,
                workflow,
                pastWork,
                request.EvidenceId,
                now,
                cancellationToken);
            if (evaluation.Evidence is null)
            {
                throw new InvalidOperationException(evaluation.Message);
            }

            ApplyReportEvidenceLink(
                workflow,
                pastWork,
                evaluation.Evidence,
                request.Actor,
                now);
            var workId = pastWork?.Id
                ?? await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
            if (await EvidenceGenerationForWorkAsync(
                    context, workflow.CaseId, workId, evaluation.Evidence, cancellationToken)
                is { } generationId)
            {
                replacementBound = await BindReplacementDeclarationAsync(
                    context, workId, generationId, evaluation.Evidence, cancellationToken);
            }
            replacementBound = await BindPairedReplacementsAsync(
                    context, workflow.CaseId, evaluation.Evidence, cancellationToken)
                || replacementBound;
        },
        cancellationToken,
        afterEvent: async (context, workflow, now) =>
        {
            // Report sent creates the after-send tasks the send recorded, when the linked
            // Sent item is a Pegasus report send. They are a consequence of the recorded
            // Sent item, which this transaction records.
            if (!replacementBound)
            {
                var send = await ReportSentAfterSendTasks.SendOfSentEvidenceAsync(
                    context,
                    workflow.CaseId,
                    request.EvidenceId,
                    cancellationToken);
                tasksCreated = await ReportSentAfterSendTasks.AddAsync(
                    context,
                    workflow,
                    send,
                    request.EvidenceId,
                    request.OperationKey,
                    request.Actor,
                    now,
                    cancellationToken);
            }
        },
        refuse: workflow => CaseLifecycleRules.RequireCanLinkReportEvidence(request.Work, StateOf(workflow)));
        return new(linked, tasksCreated);
    }

    /// <summary>
    /// The work a report action addresses when it is not the Case's current
    /// one: the Inspection (primary) work once the Audit exists, whose report
    /// is approved and sent on its own without touching the Case's state
    /// (operator, 1 October 2026). Null when the action addresses the current
    /// work, whose report facts the workflow itself carries.
    /// </summary>
    private static async Task<CaseWorkEntity?> PastWorkAsync(
        PegasusDbContext context,
        Guid caseId,
        CaseWorkSelector selector,
        CancellationToken cancellationToken)
    {
        if (selector != CaseWorkSelector.Primary)
        {
            return null;
        }

        return await PastWorkAsync(
            context,
            caseId,
            await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken),
            cancellationToken);
    }

    private static async Task<CaseWorkEntity?> PastWorkAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid currentWorkId,
        CancellationToken cancellationToken) =>
        currentWorkId == caseId ? null : await TrackedWorkAsync(context, caseId, cancellationToken);

    /// <summary>
    /// The past work a Pegasus report send proves, from the generation the
    /// send carried: null when the send was not Pegasus's own, names no
    /// generation of this Case, or is of the current work.
    /// </summary>
    private static async Task<CaseWorkEntity?> PastWorkOfGenerationAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid? generationId,
        CancellationToken cancellationToken)
    {
        if (generationId is null)
        {
            return null;
        }

        var workId = await context.Set<CaseReportGenerationEntity>()
            .AsNoTracking()
            .Where(item => item.Id == generationId && item.CaseId == caseId)
            .Select(item => (Guid?)item.WorkId)
            .SingleOrDefaultAsync(cancellationToken);
        if (workId is not { } generationWorkId)
        {
            return null;
        }

        var currentWorkId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        return generationWorkId == currentWorkId
            ? null
            : await TrackedWorkAsync(context, generationWorkId, cancellationToken);
    }

    private static Task<CaseWorkEntity> TrackedWorkAsync(
        PegasusDbContext context,
        Guid workId,
        CancellationToken cancellationToken) =>
        context.ActiveCaseWorks
            .Include(work => work.ReportApproval)
            .Include(work => work.ReportSentEvidence)
            .SingleAsync(work => work.Id == workId, cancellationToken);

    public async Task<bool> HasPollLinkAsync(
        AutoLinkReportEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ExecuteSystemWork);
        if (request.Actor.Kind != ActorKind.SystemWorker
            || request.Actor.SubjectId is not ("sent-evidence-poll" or "approved-sent-notification")
            || !request.OperationKey.StartsWith(PollSentEvidence.AutoLinkOperationKeyPrefix, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Report link recovery requires the Sent poll actor and operation.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await context.CaseWorkflowEvents.AsNoTracking().SingleOrDefaultAsync(
            item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey,
            cancellationToken);
        if (replay is null)
        {
            return false;
        }
        if (replay.EventType != "report_evidence_auto_linked"
            || replay.ActorKind != nameof(ActorKind.SystemWorker)
            || replay.ActorSubjectId is not ("sent-evidence-poll" or "approved-sent-notification"))
        {
            throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
        }
        var original = request with { Actor = ActionActor.SystemWorker(replay.ActorSubjectId) };
        var hash = Hash($"{original.GetType().FullName}|{JsonSerializer.Serialize(original, original.GetType())}");
        if (!string.Equals(replay.RequestHash, hash, StringComparison.Ordinal))
        {
            throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
        }
        return true;
    }

    public async Task<AutoLinkReportEvidenceResult> TryAutoLinkAsync(
        AutoLinkReportEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Actor);
        if (request.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(request));
        }
        if (request.EvidenceId == Guid.Empty)
        {
            throw new ArgumentException("A retained Sent-evidence identifier is required.", nameof(request));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Reason);
        if (request.OperationKey.Length > 100)
        {
            throw new ArgumentException(
                "The auto-link operation key cannot exceed 100 characters.",
                nameof(request));
        }
        if (request.Reason.Length > 500)
        {
            throw new ArgumentException(
                "The auto-link reason cannot exceed 500 characters.",
                nameof(request));
        }
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ExecuteSystemWork);

        try
        {
            return await TryAutoLinkOnceAsync(request, cancellationToken);
        }
        catch (Exception exception) when (IsConcurrencyFailure(exception))
        {
            return AutoLinkNotLinked("concurrency_conflict");
        }
    }

    public Task<CaseWorkflowRecord> UnlinkReportEvidenceAsync(
        UnlinkReportEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        var unlinkedWorkId = Guid.Empty;
        return MutateAsync(request,
            request.DeclarationId is null ? "report_evidence_unlinked" : "report_sent_mark_removed",
            async (context, workflow, now) =>
        {
            unlinkedWorkId = Guid.Empty;
            Guid workId;
            if (request.DeclarationId is { } declarationId)
            {
                var selectedWorkId = await CaseWorkScope.ResolveIdAsync(
                    context, workflow.CaseId, request.Work, cancellationToken);
                var declaration = await context.CaseDeclaredReportSends.SingleOrDefaultAsync(
                    item => item.Id == declarationId
                        && item.WorkId == selectedWorkId
                        && item.UndoneAtUtc == null,
                    cancellationToken);
                if (declaration is null)
                {
                    throw new InvalidOperationException("This report has no active mark to remove.");
                }
                workId = declaration.WorkId;
                unlinkedWorkId = workId;
                declaration.UndoneAtUtc = now;
            }
            else
            {
                await DetachSentEvidenceAsync(context, workflow, request.EvidenceId, cancellationToken);
                workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
                unlinkedWorkId = workId;
            }
            await ReconsiderMileageAsync(context, workflow, workId, now, cancellationToken);
        },
        cancellationToken,
        refuse: workflow =>
        {
            CaseMutationGuard.RequireNotArchived(workflow);
            CaseLifecycleRules.RequireCanUnlinkReportEvidence(StateOf(workflow));
        },
        eventAfterJsonSelector: (_, afterJson) => request.DeclarationId is { } declarationId
            ? JsonSerializer.Serialize(new
            {
                Workflow = JsonSerializer.Deserialize<JsonElement>(
                    afterJson ?? throw new InvalidDataException("The report-sent removal has no state snapshot.")),
                WorkId = unlinkedWorkId,
                DeclarationId = declarationId,
                EvidenceId = (Guid?)null
            })
            : afterJson);
    }

    private static async Task DetachSentEvidenceAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid evidenceId,
        CancellationToken cancellationToken)
    {
        if (workflow.ReportSentEvidenceId != evidenceId
            || workflow.ReportSentEvidence is not { } evidence
            || evidence.CaseId != workflow.CaseId)
        {
            throw new InvalidOperationException(
                "The selected report-Sent evidence is not the case's current association.");
        }
        // The Sent item of a send that carried both reports also proves
        // the Inspection's: unlinking the current work's leaves that link,
        // and the evidence stays the Case's while it holds.
        if (!await context.ActiveCaseWorks.AnyAsync(
                work => work.CaseId == workflow.CaseId && work.ReportSentEvidenceId == evidence.Id,
                cancellationToken))
        {
            evidence.CaseId = null;
            evidence.LinkedAtUtc = null;
            evidence.LinkedByKind = null;
            evidence.LinkedBySubjectId = null;
            evidence.LinkedByRolesJson = null;
        }
        workflow.ReportSentEvidenceId = null;
        workflow.ReportSentEvidence = null;
    }

    private static async Task ReconsiderMileageAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        if (snapshot is not null)
        {
            var candidateIds = await context.WorkMileageCandidates.AsNoTracking().Where(item => item.WorkId == workId)
                .Select(item => item.Id).ToArrayAsync(cancellationToken);
            var history = await context.WorkMileageDecisions.AsNoTracking().Where(item => candidateIds.Contains(item.CandidateId))
                .ToListAsync(cancellationToken);
            var reconsider = candidateIds.Where(id => history.Where(item => item.CandidateId == id)
                .OrderByDescending(item => item.Sequence).FirstOrDefault()?.Decision == "RecordedAfterReportSent").ToArray();
            if (await WorkMileageWriter.ReconsiderAsync(context, workflow.CaseId, workId, snapshot.Fields, reconsider, now, cancellationToken))
            {
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(context, workflow.CaseId, workId,
                    CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
                // The instruction is the Case's own work's, never its Audit's.
                if (workId == workflow.CaseId)
                {
                    CaseInstructionCompleteness.CompleteIfPresent(snapshot);
                }
            }
        }
    }

    public Task<CaseWorkflowRecord> CloseAsync(
        CloseCaseRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request,
            $"case_closed_{request.Outcome}",
            (context, workflow, now) =>
        {
            if (request.Outcome == CaseClosureOutcome.CreatedInError)
            {
                throw new InvalidOperationException(
                    "Created in error requires the atomic corrected-principal replacement action.");
            }
            if (request.Outcome == CaseClosureOutcome.SourceEmailUnlinked)
            {
                throw new InvalidOperationException(
                    "Cancelling on unlink requires unlinking the email that created the case.");
            }
            workflow.State = request.Outcome.ToString();
            workflow.ClosureOutcome = request.Outcome.ToString();
            CaseChaseState.Stop(workflow);
            return Task.CompletedTask;
        },
        cancellationToken,
        refuse: workflow => CaseLifecycleRules.RequireClosureIsAllowed(StateOf(workflow)),
        // A replay of a Close is exempt only while the Case is still closed; a
        // Case reopened to Report sent refuses the retried key as it always did.
        refuseReplay: workflow =>
        {
            if (!CaseLifecycleRules.IsTerminal(StateOf(workflow)))
            {
                CaseLifecycleRules.RequireClosureIsAllowed(StateOf(workflow));
            }
        });

    public Task<CaseWorkflowRecord> ReturnToEngineerAsync(
        ReturnCaseToEngineerRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, ReturnedToEngineerEvent, async (context, workflow, now) =>
        {
            workflow.State = nameof(CaseLifecycleState.ReportPreparation);
            workflow.ClosureOutcome = null;
            CaseChaseState.Stop(workflow);
            // A mark stays until staff remove it. Only a linked Sent item
            // gives way to the next send on Return to Engineer.
            if (workflow.ReportSentEvidenceId is { } evidenceId)
            {
                await DetachSentEvidenceAsync(context, workflow, evidenceId, cancellationToken);
                var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
                await ReconsiderMileageAsync(context, workflow, workId, now, cancellationToken);
            }
        },
        cancellationToken,
        refuse: workflow => CaseLifecycleRules.RequireCanReturnToEngineer(StateOf(workflow)),
        // A Case with no Engineer returns Unassigned, for an Engineer to take
        // (operator, 15 October 2026, #1213 ruling 3).
        refuseAsync: RequireAssignedEngineerEligibleAsync);

    public Task<Guid> OpenQueryAsync(OpenCaseQueryRequest request, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => OpenQueryOnceAsync(request, token), cancellationToken);

    private async Task<Guid> OpenQueryOnceAsync(OpenCaseQueryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var source = await EfWhatsAppCaseActionLocks.LockSourceAsync(context, request.WhatsAppMessageId, cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var operationKey = request.OperationKey.Trim();
        var hash = Hash($"{request.GetType().FullName}|{JsonSerializer.Serialize(request)}");
        var replayed = await ReplayQueryAsync(context, request.CaseId, operationKey, hash, cancellationToken);
        if (replayed is { } replayId)
        {
            return replayId;
        }

        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        CaseQueryRules.RequireCanOpen(
            ReportIsSent(workflow),
            workflow.ArchivedAtUtc is not null);
        WhatsAppMessageCaseLinkEntity? whatsAppLink = null;
        if (request.WhatsAppMessageId.HasValue)
        {
            whatsAppLink = await EfWhatsAppCaseActionLocks.LockStandingAsync(
                context, request.CaseId, source, outbound: false, cancellationToken);
            if (whatsAppLink.CaseQueryId is not null)
            {
                throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
            }
        }

        var now = timeProvider.GetUtcNow();
        var beforeVersion = workflow.Version;
        var beforeJson = CaseQueryLedger.SnapshotState(workflow);
        Guid queryId;
        string eventType;
        if (request.RetainedMessageId is { } messageId)
        {
            queryId = await CaseQueryLedger.OpenForMessageAsync(
                context, workflow, messageId, request.Actor, operationKey, request.CategoryType, request.Category, now, cancellationToken);
            eventType = CaseQueryLedger.QueryReceivedEvent;
            CaseQueryLedger.NotifyQueryReceived(context, workflow, request.Actor, now);
        }
        else
        {
            queryId = CaseQueryLedger.OpenLogged(context, workflow, request, now);
            eventType = CaseQueryLedger.QueryLoggedEvent;
        }

        if (whatsAppLink is not null)
        {
            whatsAppLink.CaseQueryId = queryId;
            EfOrganizationAdministration.AddHistory(
                context, "whatsapp_message", whatsAppLink.MessageId, "whatsapp_query_opened", request.Actor,
                $"whatsapp-query:{queryId:N}", now, null,
                new { CaseId = request.CaseId }, new { CaseId = request.CaseId, Recorded = queryId },
                "whatsapp-case-actions/v1");
        }
        CaseMutationGuard.Advance(workflow);
        CaseQueryLedger.AddQueryHistory(
            context, workflow, beforeVersion, eventType, request.Actor, operationKey, hash, null, now, beforeJson);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return queryId;
    }

    public Task<CaseWorkflowRecord> MarkQueryDoneAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken) =>
        ActOnQueryAsync(
            request,
            CaseQueryLedger.QueryResolvedEvent,
            async (context, workflow, query, now) =>
            {
                CaseQueryRules.RequireCanMarkDone(query.ClosedAtUtc is null, workflow.ArchivedAtUtc is not null);
                await CaseQueryLedger.MarkDoneAsync(
                    context, workflow, query, request.Actor.Kind, request.Actor.SubjectId, now, null, cancellationToken);
                return null;
            },
            cancellationToken);

    public Task<CaseWorkflowRecord> ReopenQueryAsync(
        CaseQueryActRequest request,
        CancellationToken cancellationToken) =>
        ActOnQueryAsync(
            request,
            CaseQueryLedger.QueryReopenedEvent,
            (context, workflow, query, now) =>
            {
                var closed = query.ClosedAs == nameof(CaseQueryClosure.Resolved);
                CaseQueryRules.RequireCanReopen(
                    closed,
                    workflow.ArchivedAtUtc is not null,
                    CaseLifecycleRules.IsTerminal(StateOf(workflow)));
                CaseQueryLedger.Reopen(workflow, query);
                return Task.FromResult<string?>(null);
            },
            cancellationToken);

    public Task<CaseWorkflowRecord> AssignQueryAsync(
        AssignCaseQueryRequest request,
        CancellationToken cancellationToken) =>
        ActOnQueryAsync(
            request.QueryId,
            request.Actor,
            request.OperationKey,
            request,
            CaseQueryLedger.QueryAssignedEvent,
            async (context, workflow, query, now) =>
            {
                CaseQueryRules.RequireCanMarkDone(query.ClosedAtUtc is null, workflow.ArchivedAtUtc is not null);
                return await CaseQueryLedger.AssignAsync(
                    context, workflow, query, request.Actor, request.AssigneeStaffId, now, cancellationToken);
            },
            cancellationToken);

    public Task<CaseWorkflowRecord> ChangeQueryCategoryAsync(
        ChangeCaseQueryCategoryRequest request,
        CancellationToken cancellationToken) =>
        ActOnQueryAsync(
            request.QueryId,
            request.Actor,
            request.OperationKey,
            request,
            CaseQueryLedger.QueryCategoryChangedEvent,
            (context, workflow, query, now) =>
            {
                var notWithdrawn = query.ClosedAs != nameof(CaseQueryClosure.Withdrawn);
                CaseQueryRules.RequireCanChangeCategory(notWithdrawn, workflow.ArchivedAtUtc is not null);
                return Task.FromResult<string?>(
                    CaseQueryLedger.ChangeCategory(query, request.CategoryType, request.Category));
            },
            cancellationToken);

    public Task<CaseWorkflowRecord> ReopenAsync(ReopenCaseRequest request, CancellationToken cancellationToken) =>
        MutateAsync(request, $"case_reopened_{request.Destination}", async (context, workflow, now) =>
        {
            if (request.Destination != CaseReopenDestination.NotReady)
            {
                await RecordPastNotReadyAsync(
                    context, workflow, request.Destination == CaseReopenDestination.Review, cancellationToken);
            }

            workflow.State = request.Destination!.Value.ToString();
            workflow.ClosureOutcome = null;
            if (request.Destination == CaseReopenDestination.NotReady)
            {
                var due = workflow.DueWork;
                if (due is null)
                {
                    context.CaseDueWork.Add(new()
                    {
                        CaseId = workflow.CaseId,
                        Workflow = workflow,
                        MissingMaterialReason = request.Reason,
                        State = nameof(CaseDueWorkState.Scheduled),
                        NextChaseAtUtc = CaseChaseSchedule.NextChaseAt(now, (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).ChaseIntervalDays),
                        Version = 0
                    });
                }
                else
                {
                    due.MissingMaterialReason = request.Reason;
                    due.State = nameof(CaseDueWorkState.Scheduled);
                    due.NextChaseAtUtc = CaseChaseSchedule.NextChaseAt(now, (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).ChaseIntervalDays);
                    due.Version++;
                }
            }
            else
            {
                CaseChaseState.Stop(workflow);
            }

        },
        cancellationToken,
        refuse: workflow => CaseLifecycleRules.RequireCanBeReopened(StateOf(workflow)),
        refuseAsync: async (context, workflow, token) =>
            CaseLifecycleRules.RequireReopenDestinationIsAllowed(
                request.Destination,
                workflow.ReportSentEvidence is not null
                    || await HasActiveCurrentDeclarationAsync(context, workflow.CaseId, token)),
        refuseReplayAsync: async (context, workflow, token) =>
            CaseLifecycleRules.RequireReopenDestinationIsAllowed(
                request.Destination,
                workflow.ReportSentEvidence is not null
                    || await HasActiveCurrentDeclarationAsync(context, workflow.CaseId, token)));

    public Task<CaseWorkflowRecord> ArchiveAsync(
        ArchiveCaseRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, "case_archived", async (context, workflow, now) =>
        {
            CaseLifecycleRules.RequireArchiveReadiness(
                await LoadArchiveReadinessAsync(context, workflow.Case, cancellationToken));
            await CaseTerminalReadinessGuard.RequireNoOpenTasksAsync(
                context,
                workflow.CaseId,
                cancellationToken);

            workflow.ArchivedAtUtc = now;
            workflow.ArchivedByKind = request.Actor.Kind.ToString();
            workflow.ArchivedBySubjectId = request.Actor.SubjectId;
            workflow.ArchivedByRolesJson = RolesJson(request.Actor);
            workflow.ArchiveReason = request.Reason.Trim();
        },
        cancellationToken,
        refuse: workflow =>
        {
            CaseMutationGuard.RequireNotArchived(workflow);
            CaseLifecycleRules.RequireCanBeArchived(StateOf(workflow));
        });

    public Task<CaseDueWork> RecordManualChaseAsync(ManualChaseRecord request, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => RecordManualChaseOnceAsync(request, token), cancellationToken);

    private async Task<CaseDueWork> RecordManualChaseOnceAsync(
        ManualChaseRecord request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var source = await EfWhatsAppCaseActionLocks.LockSourceAsync(context, request.WhatsAppMessageId, cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        if (await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == request.OperationKey.Trim(),
                cancellationToken))
        {
            throw new CaseOperationConflictException(
                request.CaseId,
                request.OperationKey.Trim());
        }

        var hash = RequestHash(request);
        var replay = await context.CaseManualChases.AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey, cancellationToken);
        if (replay is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(replay.RequestHash), Convert.FromHexString(hash)))
            {
                throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
            }
            var replayedDue = await context.CaseDueWork.AsNoTracking()
                .Include(item => item.Workflow)
                .ThenInclude(workflow => workflow.Case)
                .SingleAsync(item => item.CaseId == request.CaseId, cancellationToken);
            return Map(replayedDue);
        }

        var workflow = await context.CaseWorkflows
                .Include(item => item.Case)
                .Include(item => item.DueWork)
                .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        CaseMutationGuard.RequireMutable(workflow);
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, timeProvider.GetUtcNow());
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedCaseVersion);
        var due = workflow.DueWork
            ?? throw new InvalidOperationException(RecordManualCaseChase.NoDueWorkRefusal);
        if (due.State != nameof(CaseDueWorkState.Scheduled))
        {
            throw new InvalidOperationException(RecordManualCaseChase.NotScheduledRefusal);
        }
        // Keep the chase on the locked message's standing link in the
        // same transaction. Only one chase may use an outbound message.
        WhatsAppMessageCaseLinkEntity? whatsAppLink = null;
        if (request.WhatsAppMessageId.HasValue)
        {
            whatsAppLink = await EfWhatsAppCaseActionLocks.LockStandingAsync(
                context, request.CaseId, source, outbound: true, cancellationToken);
            if (whatsAppLink.CaseManualChaseId is not null)
            {
                throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
            }
        }

        var chase = ApplyChase(
            context,
            workflow,
            due,
            request.Channel,
            request.TargetPartyOrAddress,
            request.AttemptedAtUtc,
            request.Outcome,
            request.Note,
            request.OperationKey,
            hash,
            request.Actor.Kind,
            request.Actor.SubjectId,
            request.Actor.Roles,
            request.Actor.ViaConnector,
            "manual_chase_recorded",
            timeProvider.GetUtcNow(),
            (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).ChaseIntervalDays);
        if (whatsAppLink is not null)
        {
            whatsAppLink.CaseManualChaseId = chase.Id;
            EfOrganizationAdministration.AddHistory(
                context, "whatsapp_message", whatsAppLink.MessageId, "whatsapp_chase_recorded", request.Actor,
                request.OperationKey.Trim(), timeProvider.GetUtcNow(), null,
                new { CaseId = request.CaseId }, new { CaseId = request.CaseId, Recorded = chase.Id },
                "whatsapp-case-actions/v1");
        }

        CaseMutationGuard.EndWriteLease(workflow);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(due);
    }

    /// <summary>
    /// Records one chase of scheduled due work: the chase row, the due work's
    /// most recent attempt and next chase, and the Case event, each version
    /// advanced once. The caller holds the workflow lock and has made its own
    /// checks; the actor is passed as stored, so a send observed by the
    /// Worker records the staff member who sent it without rebuilding them.
    /// </summary>
    /// <returns>The chase row it added.</returns>
    internal static CaseManualChaseEntity ApplyChase(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CaseDueWorkEntity due,
        string channel,
        string targetPartyOrAddress,
        DateTimeOffset attemptedAtUtc,
        string outcome,
        string? note,
        string operationKey,
        string requestHash,
        ActorKind actorKind,
        string actorSubjectId,
        IReadOnlyCollection<StaffRole> actorRoles,
        bool viaConnector,
        string eventType,
        DateTimeOffset occurredAtUtc,
        int chaseIntervalDays)
    {
        due.MostRecentChannel = channel;
        due.MostRecentOutcome = outcome;
        due.MostRecentNote = note;
        due.NextChaseAtUtc = CaseChaseSchedule.NextChaseAt(attemptedAtUtc, chaseIntervalDays);
        due.Version++;
        workflow.Version++;
        var chase = new CaseManualChaseEntity
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actorKind.ToString(),
            ActorSubjectId = actorSubjectId,
            ActorRolesJson = RolesJson(actorRoles),
            Channel = channel,
            TargetPartyOrAddress = targetPartyOrAddress,
            AttemptedAtUtc = attemptedAtUtc,
            Outcome = outcome,
            Note = note,
            ResultingVersion = workflow.Version
        };
        context.CaseManualChases.Add(chase);
        AddEvent(
            context,
            workflow,
            actorKind,
            actorSubjectId,
            actorRoles,
            viaConnector,
            operationKey.Trim(),
            ManualChaseHistoryDetail(channel, targetPartyOrAddress, outcome, note),
            requestHash,
            eventType,
            workflow.Version - 1,
            workflow.Version,
            occurredAtUtc,
            beforeJson: null,
            afterJson: JsonSerializer.Serialize(new
            {
                Channel = channel.Trim(),
                Recipient = targetPartyOrAddress.Trim(),
                Content = note?.Trim(),
                Outcome = outcome.Trim(),
                DueWork = Map(due)
            }));
        return chase;
    }

    private Task<CaseWorkflowRecord> MutateAsync(
        CaseMutationRequest request,
        string eventType,
        Func<PegasusDbContext, CaseWorkflowEntity, DateTimeOffset, Task> apply,
        CancellationToken cancellationToken,
        string? discriminator = null,
        Action<CaseWorkflowEntity>? refuse = null,
        Func<PegasusDbContext, CaseWorkflowEntity, CancellationToken, Task>? refuseAsync = null,
        Action? onReplay = null,
        Action<CaseWorkflowEntity>? refuseReplay = null,
        Func<PegasusDbContext, CaseWorkflowEntity, CancellationToken, Task>? refuseReplayAsync = null,
        Func<PegasusDbContext, CaseWorkflowEntity, DateTimeOffset, Task>? afterEvent = null,
        Func<CaseWorkflowEntity, string>? eventTypeSelector = null,
        Func<CaseWorkflowEntity, string>? eventReasonSelector = null,
        Func<CaseWorkflowEntity, string?, string?>? eventAfterJsonSelector = null) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => MutateOnceAsync(
                request, eventType, apply, token, discriminator, afterEvent: afterEvent,
                refuse: refuse, refuseAsync: refuseAsync, onReplay: onReplay, refuseReplay: refuseReplay,
                refuseReplayAsync: refuseReplayAsync, eventTypeSelector: eventTypeSelector,
                eventReasonSelector: eventReasonSelector, eventAfterJsonSelector: eventAfterJsonSelector),
            cancellationToken);

    private async Task<CaseWorkflowRecord> MutateOnceAsync(
        CaseMutationRequest request,
        string eventType,
        Func<PegasusDbContext, CaseWorkflowEntity, DateTimeOffset, Task> apply,
        CancellationToken cancellationToken,
        string? discriminator = null,
        Func<PegasusDbContext, CaseWorkflowEntity, DateTimeOffset, Task>? afterEvent = null,
        Action<CaseWorkflowEntity>? refuse = null,
        Func<PegasusDbContext, CaseWorkflowEntity, CancellationToken, Task>? refuseAsync = null,
        Action? onReplay = null,
        Action<CaseWorkflowEntity>? refuseReplay = null,
        Func<PegasusDbContext, CaseWorkflowEntity, CancellationToken, Task>? refuseReplayAsync = null,
        Func<CaseWorkflowEntity, string>? eventTypeSelector = null,
        Func<CaseWorkflowEntity, string>? eventReasonSelector = null,
        Func<CaseWorkflowEntity, string?, string?>? eventAfterJsonSelector = null)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var operationKey = request.OperationKey.Trim();
        var hashRequest = request is MarkReportSentRequest markRequest
            ? markRequest with { EditLeaseToken = string.Empty }
            : request;
        var hash = Hash(
            $"{hashRequest.GetType().FullName}|{JsonSerializer.Serialize(hashRequest, hashRequest.GetType())}|{discriminator}");
        if (await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == operationKey,
                cancellationToken))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        var replay = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == operationKey,
                cancellationToken);
        if (replay is not null)
        {
            if (!string.Equals(replay.RequestHash, hash, StringComparison.Ordinal))
            {
                throw new CaseOperationConflictException(request.CaseId, request.OperationKey);
            }
            var replayWorkflow = await WorkflowQuery(context, tracking: false).SingleAsync(item => item.CaseId == request.CaseId, cancellationToken);
            if (request is MarkReportSentRequest && IsReportMarkEvent(replay))
            {
                var markOutcome = JsonSerializer.Deserialize<ReportMarkHistoryOutcome>(
                    replay.ResultJson ?? throw new InvalidDataException("The report-sent event has no state snapshot."))
                    ?? throw new InvalidDataException("The report-sent event has no outcome.");
                return RestoreReportMarkWorkflow(Map(replayWorkflow), markOutcome);
            }
            // The few refusals Core kept for a replay (Close, Reopen), asked of the workflow already read.
            refuseReplay?.Invoke(replayWorkflow);
            if (refuseReplayAsync is not null)
            {
                await refuseReplayAsync(context, replayWorkflow, cancellationToken);
            }
            onReplay?.Invoke();
            return Map(replayWorkflow);
        }

        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        // The command's state refusal, asked of the workflow read under the lock
        // and before the archive, terminal, lease and version checks. A replay
        // has already returned above, so it is never asked again.
        refuse?.Invoke(workflow);
        if (refuseAsync is not null)
        {
            // The same, for a refusal that reads (an Engineer's eligibility) in this transaction.
            await refuseAsync(context, workflow, cancellationToken);
        }

        if (request is ReopenCaseRequest or ArchiveCaseRequest)
        {
            CaseMutationGuard.RequireNotArchived(workflow);
        }
        else
        {
            CaseMutationGuard.RequireMutable(workflow);
        }
        var now = timeProvider.GetUtcNow();
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, now);
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedVersion);
        var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
        var beforeVersion = workflow.Version;
        var beforeState = workflow.State;
        await apply(context, workflow, now);
        if (!string.Equals(workflow.State, beforeState, StringComparison.Ordinal))
        {
            workflow.StateEnteredAtUtc = now;
        }

        workflow.Version = checked(workflow.Version + 1);
        // An archived Case cannot be released or edited, so no lease outlives its archive.
        if (workflow.ArchivedAtUtc is not null)
        {
            CaseMutationGuard.ClearLease(workflow);
            CaseMutationGuard.ClearRequest(workflow);
        }
        else
        {
            CaseMutationGuard.EndWriteLease(workflow);
        }
        var afterJson = JsonSerializer.Serialize(HistoryValue(workflow));
        var recordedEventType = eventTypeSelector?.Invoke(workflow) ?? eventType;
        var recordedReason = eventReasonSelector?.Invoke(workflow) ?? request.Reason.Trim();
        var recordedAfterJson = eventAfterJsonSelector?.Invoke(workflow, afterJson) ?? afterJson;
        AddEvent(
            context,
            workflow,
            request.Actor,
            operationKey,
            recordedReason,
            hash,
            recordedEventType,
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            recordedAfterJson);
        if (afterEvent is not null)
        {
            await afterEvent(context, workflow, now);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(workflow);
    }

    private async Task<AutoLinkReportEvidenceResult> TryAutoLinkOnceAsync(
        AutoLinkReportEvidenceRequest request,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(
            context,
            request.CaseId,
            cancellationToken);
        var operationKey = request.OperationKey.Trim();
        var requestHash = Hash(
            $"{request.GetType().FullName}|{JsonSerializer.Serialize(request, request.GetType())}");
        if (await context.CaseEditLeaseOperations
                .AsNoTracking()
                .AnyAsync(
                    item => item.CaseId == request.CaseId
                        && item.OperationKey == operationKey,
                    cancellationToken))
        {
            throw new CaseOperationConflictException(request.CaseId, operationKey);
        }

        var replay = await context.CaseWorkflowEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.OperationKey == operationKey,
                cancellationToken);
        if (replay is not null)
        {
            if (!string.Equals(replay.RequestHash, requestHash, StringComparison.Ordinal))
            {
                throw new CaseOperationConflictException(request.CaseId, operationKey);
            }

            var replayWorkflow = await AutoLinkWorkflowQuery(context, tracking: false)
                .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken);
            if (replay.EventType == "report_evidence_auto_linked" && replayWorkflow is not null)
            {
                // The current work's evidence as it was linked: Report sent.
                if (replayWorkflow.State == nameof(CaseLifecycleState.ReportSent)
                    && replayWorkflow.ReportSentEvidenceId == request.EvidenceId
                    && replayWorkflow.ReportSentEvidence?.CaseId == request.CaseId)
                {
                    return AutoLinkLinked(replayWorkflow);
                }

                // The Inspection report's evidence, linked on its own work
                // once the Audit drives the Case.
                if (await context.ActiveCaseWorks
                        .AsNoTracking()
                        .AnyAsync(
                            work => work.CaseId == request.CaseId
                                && work.ReportSentEvidenceId == request.EvidenceId,
                            cancellationToken))
                {
                    return AutoLinkLinkedOnPastWork(replayWorkflow, request.EvidenceId);
                }
            }

            return AutoLinkNotLinked("concurrency_conflict");
        }

        var workflow = await AutoLinkWorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken);
        if (workflow is null)
        {
            return AutoLinkNotLinked("case_not_found");
        }
        if (workflow.ArchivedAtUtc is not null
            || !Enum.TryParse<CaseLifecycleState>(
                workflow.State,
                ignoreCase: false,
                out var lifecycleState)
            || CaseLifecycleRules.IsTerminal(lifecycleState))
        {
            return AutoLinkNotLinked("case_not_mutable");
        }

        var now = timeProvider.GetUtcNow();
        var markBlockReason = await ReportMarkEvidenceBlockReasonAsync(
            context,
            workflow.CaseId,
            request.EvidenceId,
            request.GenerationId,
            request.SecondGenerationId,
            cancellationToken);
        if (markBlockReason is not null)
        {
            return AutoLinkNotLinked(markBlockReason);
        }

        // The works the evidence proves: the one the send's generation names,
        // the current work when the send was not Pegasus's own, and the other
        // work too when one send carried both reports (operator, 12 October
        // 2026). Every work is weighed before any is linked, then each that
        // may take the evidence takes it.
        var targets = new List<CaseWorkEntity?>
        {
            await PastWorkOfGenerationAsync(context, workflow.CaseId, request.GenerationId, cancellationToken)
        };
        if (request.SecondGenerationId is { } secondGenerationId
            && await IsGenerationOfCaseAsync(context, workflow.CaseId, secondGenerationId, cancellationToken))
        {
            var secondWork = await PastWorkOfGenerationAsync(context, workflow.CaseId, secondGenerationId, cancellationToken);
            if (secondWork?.Id != targets[0]?.Id)
            {
                targets.Add(secondWork);
            }
        }
        var linkable = new List<(CaseWorkEntity? Work, CaseReportSentEvidenceEntity Evidence)>();
        string? notLinkedReason = null;
        foreach (var target in targets)
        {
            var evaluation = await EvaluateReportEvidenceLinkAsync(
                context,
                workflow,
                target,
                request.EvidenceId,
                now,
                cancellationToken);
            if (evaluation.Evidence is null)
            {
                if (evaluation.ReasonCode == "report_mark_active")
                {
                    return AutoLinkNotLinked(evaluation.ReasonCode);
                }
                notLinkedReason ??= evaluation.ReasonCode;
                continue;
            }
            linkable.Add((target, evaluation.Evidence));
        }
        if (linkable.Count == 0)
        {
            return AutoLinkNotLinked(notLinkedReason!);
        }

        var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
        var beforeVersion = workflow.Version;
        foreach (var (target, evidence) in linkable)
        {
            ApplyReportEvidenceLink(workflow, target, evidence, request.Actor, now);
        }
        CaseMutationGuard.Advance(workflow);
        var afterJson = JsonSerializer.Serialize(HistoryValue(workflow));
        AddEvent(
            context,
            workflow,
            request.Actor,
            operationKey,
            request.Reason.Trim(),
            requestHash,
            "report_evidence_auto_linked",
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            afterJson);
        // Report sent creates the after-send tasks the send recorded. The Worker holds no
        // lease, and the tasks are a consequence of the Sent item this transaction records.
        IReadOnlyList<CaseTaskRecord> tasksCreated = await ReportSentAfterSendTasks.AddAsync(
            context,
            workflow,
            request.SendOperationId is { } sendOperationId
                ? await ReportSentAfterSendTasks.SendAsync(context, workflow.CaseId, sendOperationId, cancellationToken)
                : null,
            request.EvidenceId,
            operationKey,
            request.Actor,
            now,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var committed = linkable.Any(link => link.Work is null)
            ? AutoLinkLinked(workflow)
            : AutoLinkLinkedOnPastWork(workflow, request.EvidenceId);
        return committed with { TasksCreated = tasksCreated };
    }

    private static Task<bool> IsGenerationOfCaseAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid generationId,
        CancellationToken cancellationToken) =>
        context.Set<CaseReportGenerationEntity>()
            .AsNoTracking()
            .AnyAsync(item => item.Id == generationId && item.CaseId == caseId, cancellationToken);

    private static Task<Guid?> EvidenceGenerationForWorkAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        CaseReportSentEvidenceEntity evidence,
        CancellationToken cancellationToken) =>
        (from operation in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
         join mailbox in context.Set<ApprovedMailboxEntity>().AsNoTracking()
             on operation.MailboxId equals mailbox.Id
         from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
         where operation.Purpose == StaffMailPurpose.CaseReport
             && operation.State == StaffMailState.Sent
             && mailbox.Address == evidence.MailboxIdentity
             && operation.ObservedSentImmutableMessageId == evidence.ImmutableItemIdentity
             && (generation.Id == operation.ContextId || generation.Id == operation.SecondContextId)
             && generation.CaseId == caseId
             && generation.WorkId == workId
         orderby operation.ObservedSentAtUtc descending
         select (Guid?)generation.Id)
        .FirstOrDefaultAsync(cancellationToken);

    private static async Task<bool> HasActiveCurrentDeclarationAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        return await context.CaseDeclaredReportSends.AnyAsync(
            item => item.WorkId == workId && item.UndoneAtUtc == null,
            cancellationToken);
    }

    private static async Task<bool> BindReplacementDeclarationAsync(
        PegasusDbContext context,
        Guid workId,
        Guid generationId,
        CaseReportSentEvidenceEntity evidence,
        CancellationToken cancellationToken)
    {
        var declaration = await context.CaseDeclaredReportSends.SingleOrDefaultAsync(
            item => item.WorkId == workId
                && item.GenerationId == generationId
                && item.UndoneAtUtc != null
                && (item.ReplacementEvidenceId == null || item.ReplacementEvidenceId == evidence.Id)
                && item.MarkedAtUtc <= evidence.DiscoveredAtUtc
                && evidence.DiscoveredAtUtc < item.UndoneAtUtc,
            cancellationToken);
        if (declaration is null)
        {
            return false;
        }

        if (declaration.ReplacementEvidenceId is null)
        {
            declaration.ReplacementEvidenceId = evidence.Id;
        }
        return true;
    }

    /// <summary>
    /// Binds the e-mail as the exact replacement of every retired mark of the
    /// Case it may replace on any work: a mark awaiting a replacement for a
    /// report this exact send carried, active when the e-mail was first
    /// discovered. True when the e-mail stands as a replacement, bound now or
    /// before. The mark's tasks stand for the send, so linking the e-mail to
    /// either work of a send that carried both creates no second set, in
    /// whichever order staff link them; and once bound, the mark is no other
    /// e-mail's to replace, so a different send keeps its own tasks.
    /// </summary>
    private static async Task<bool> BindPairedReplacementsAsync(
        PegasusDbContext context,
        Guid caseId,
        CaseReportSentEvidenceEntity evidence,
        CancellationToken cancellationToken)
    {
        var declarations = await context.CaseDeclaredReportSends
            .Where(declaration => declaration.Work.CaseId == caseId && declaration.Work.UndoneAtUtc == null
                && (declaration.ReplacementEvidenceId == evidence.Id
                    || (declaration.ReplacementEvidenceId == null
                        && declaration.UndoneAtUtc != null
                        && declaration.MarkedAtUtc <= evidence.DiscoveredAtUtc
                        && evidence.DiscoveredAtUtc < declaration.UndoneAtUtc
                        && (from operation in context.Set<StaffMailSendOperationEntity>()
                            join mailbox in context.Set<ApprovedMailboxEntity>()
                                on operation.MailboxId equals mailbox.Id
                            where operation.Purpose == StaffMailPurpose.CaseReport
                                && operation.State == StaffMailState.Sent
                                && mailbox.Address == evidence.MailboxIdentity
                                && operation.ObservedSentImmutableMessageId == evidence.ImmutableItemIdentity
                                && (operation.ContextId == declaration.GenerationId
                                    || operation.SecondContextId == declaration.GenerationId)
                            select operation.Id).Any())))
            .ToListAsync(cancellationToken);
        foreach (var declaration in declarations.Where(item => item.ReplacementEvidenceId is null))
        {
            declaration.ReplacementEvidenceId = evidence.Id;
        }
        return declarations.Count > 0;
    }

    private static async Task<string?> ReportMarkEvidenceBlockReasonAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid evidenceId,
        Guid? firstGenerationId,
        Guid? secondGenerationId,
        CancellationToken cancellationToken)
    {
        var generationIds = new[] { firstGenerationId, secondGenerationId }.OfType<Guid>().Distinct().ToArray();
        if (generationIds.Length == 0)
        {
            return null;
        }

        return await (
            from evidence in context.CaseReportSentEvidence.AsNoTracking()
            from declaration in context.CaseDeclaredReportSends.AsNoTracking()
            join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                on new { declaration.GenerationId, declaration.WorkId }
                equals new { GenerationId = generation.Id, generation.WorkId }
            where evidence.Id == evidenceId
                && generation.CaseId == caseId
                && generationIds.Contains(generation.Id)
                && declaration.MarkedAtUtc <= evidence.DiscoveredAtUtc
                && (declaration.UndoneAtUtc == null || evidence.DiscoveredAtUtc < declaration.UndoneAtUtc)
            select declaration.UndoneAtUtc == null
                ? "report_mark_active"
                : "report_mark_replacement_requires_staff")
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task<bool> IsPairedEvidenceForWorkReuseAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid targetWorkId,
        CaseReportSentEvidenceEntity evidence,
        CancellationToken cancellationToken)
    {
        var linkedWorkIds = await context.ActiveCaseWorks.AsNoTracking()
            .Where(work => work.CaseId == workflow.CaseId && work.ReportSentEvidenceId == evidence.Id)
            .Select(work => work.Id)
            .ToListAsync(cancellationToken);
        if (workflow.ReportSentEvidenceId == evidence.Id)
        {
            linkedWorkIds.Add(await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken));
        }

        var otherWorkIds = linkedWorkIds.Where(workId => workId != targetWorkId).Distinct().ToArray();
        if (otherWorkIds.Length == 0)
        {
            return false;
        }

        return await (
            from operation in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            join mailbox in context.Set<ApprovedMailboxEntity>().AsNoTracking()
                on operation.MailboxId equals mailbox.Id
            join firstGeneration in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                on operation.ContextId equals firstGeneration.Id
            join secondGeneration in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                on operation.SecondContextId equals (Guid?)secondGeneration.Id
            where operation.Purpose == StaffMailPurpose.CaseReport
                && operation.State == StaffMailState.Sent
                && operation.ObservedSentImmutableMessageId == evidence.ImmutableItemIdentity
                && mailbox.Address == evidence.MailboxIdentity
                && ((firstGeneration.CaseId == workflow.CaseId
                        && firstGeneration.WorkId == targetWorkId
                        && secondGeneration.CaseId == workflow.CaseId
                        && otherWorkIds.Contains(secondGeneration.WorkId))
                    || (secondGeneration.CaseId == workflow.CaseId
                        && secondGeneration.WorkId == targetWorkId
                        && firstGeneration.CaseId == workflow.CaseId
                        && otherWorkIds.Contains(firstGeneration.WorkId)))
            select operation.Id)
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// Whether <paramref name="evidenceId"/> may be linked as the report-Sent
    /// evidence of the current work (<paramref name="pastWork"/> null: the
    /// workflow's own, from Report preparation) or of a past work (the
    /// Inspection once the Audit exists: its own row, in any Case state).
    /// </summary>
    private static async Task<ReportEvidenceLinkEvaluation> EvaluateReportEvidenceLinkAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CaseWorkEntity? pastWork,
        Guid evidenceId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (pastWork is null && workflow.State != nameof(CaseLifecycleState.ReportPreparation))
        {
            return new(
                null,
                "case_not_report_preparation",
                "Report-Sent evidence can be linked only from Report preparation.");
        }

        var evidence = await context.CaseReportSentEvidence
            .SingleOrDefaultAsync(item => item.Id == evidenceId, cancellationToken);
        if (evidence is null)
        {
            return new(
                null,
                "evidence_not_found",
                "The retained approved-mailbox Sent evidence does not exist.");
        }

        var workId = pastWork?.Id
            ?? await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        if (await context.CaseDeclaredReportSends.AnyAsync(
                item => item.WorkId == workId && item.UndoneAtUtc == null,
                cancellationToken))
        {
            return new(null, "report_mark_active", "The report has an active sent mark.");
        }

        var evidenceAggregateId = evidence.Id.ToString("D");
        var hasAuthoritativeRetention =
            evidence.DiscoveredByKind == nameof(ActorKind.SystemWorker)
            && await context.ActionHistory
                .AsNoTracking()
                .AnyAsync(
                    item => item.AggregateType == "report_sent_evidence"
                        && item.AggregateId == evidenceAggregateId
                        && item.EventKind == "report_sent_evidence_retained"
                        && item.ActorKind == evidence.DiscoveredByKind
                        && item.ActorSubjectId == evidence.DiscoveredBySubjectId
                        && item.CorrelationId == evidence.RetentionOperationKey
                        && item.Outcome == "Succeeded",
                    cancellationToken);
        if (!hasAuthoritativeRetention)
        {
            return new(
                null,
                "evidence_not_authoritatively_retained",
                "The report-Sent evidence has no authoritative approved-mailbox retention record.");
        }

        if ((pastWork is null ? workflow.ReportSentEvidenceId : pastWork.ReportSentEvidenceId) is not null)
        {
            return new(
                null,
                "case_already_has_report_evidence",
                "The case already has current report-Sent evidence.");
        }
        if (evidence.CaseId is { } existingCaseId && existingCaseId != workflow.CaseId)
        {
            return new(
                null,
                "evidence_already_linked",
                "The retained approved-mailbox Sent evidence is already linked to a case.");
        }
        if (evidence.CaseId == workflow.CaseId
            && !await IsPairedEvidenceForWorkReuseAsync(
                context,
                workflow,
                workId,
                evidence,
                cancellationToken))
        {
            return new(
                null,
                "evidence_already_linked",
                "The retained approved-mailbox Sent evidence is already linked to a case.");
        }
        if (evidence.SentAtUtc > now || evidence.DiscoveredAtUtc > now)
        {
            return new(
                null,
                "evidence_future_dated",
                "Future-dated retained Sent evidence cannot enter post-report work.");
        }
        var reportApproval = pastWork is null ? workflow.ReportApproval : pastWork.ReportApproval;
        if (reportApproval is { } approval
            && evidence.SentAtUtc < approval.ApprovedAtUtc)
        {
            return new(
                null,
                "evidence_predates_report_approval",
                "Retained Sent evidence cannot predate the current report approval.");
        }

        if (pastWork is not null)
        {
            // The Inspection report's evidence, once the Audit exists, is
            // anchored to nothing but its own approval: it may have been sent
            // before or after Create audit (operator, 1 October 2026).
            return new(evidence, null, null);
        }

        // Create audit is itself a transition into Report preparation, and the
        // Audit's report is sent after it: evidence older than the Audit work
        // belongs to the Inspection.
        var auditCreatedAtUtc = await context.ActiveCaseWorks
            .AsNoTracking()
            .Where(item => item.CaseId == workflow.CaseId && item.Kind == CaseWorkKinds.Audit)
            .Select(item => (DateTimeOffset?)item.CreatedAtUtc)
            .SingleOrDefaultAsync(cancellationToken);
        if (auditCreatedAtUtc is { } auditCreated && evidence.SentAtUtc < auditCreated)
        {
            return new(
                null,
                "evidence_predates_audit",
                "Retained Sent evidence must follow the creation of the Audit.");
        }

        var followsReportPreparation = await context.CaseWorkflowEvents
            .AsNoTracking()
            .AnyAsync(
                item => item.CaseId == workflow.CaseId
                    && item.OccurredAtUtc <= evidence.SentAtUtc
                    && (item.EventType == "state_ReportPreparation"
                        || item.EventType == "case_reopened_ReportPreparation"
                        || item.EventType == "audit_created"),
                cancellationToken);
        if (!followsReportPreparation)
        {
            return new(
                null,
                "evidence_predates_report_preparation",
                "Retained Sent evidence must follow an authoritative Report preparation transition.");
        }

        return new(evidence, null, null);
    }

    private static void ApplyReportEvidenceLink(
        CaseWorkflowEntity workflow,
        CaseWorkEntity? pastWork,
        CaseReportSentEvidenceEntity evidence,
        ActionActor actor,
        DateTimeOffset linkedAtUtc)
    {
        if (evidence.CaseId is null)
        {
            evidence.CaseId = workflow.CaseId;
            evidence.LinkedAtUtc = linkedAtUtc;
            evidence.LinkedByKind = actor.Kind.ToString();
            evidence.LinkedBySubjectId = actor.SubjectId;
            evidence.LinkedByRolesJson = RolesJson(actor);
        }
        if (pastWork is not null)
        {
            // The Inspection report's evidence, once the Audit drives the
            // Case: on its own work, and the Case's state stays the Audit's.
            pastWork.ReportSentEvidenceId = evidence.Id;
            pastWork.ReportSentEvidence = evidence;
            return;
        }

        workflow.IsUrgent = false;
        workflow.ReportSentEvidenceId = evidence.Id;
        workflow.ReportSentEvidence = evidence;
        workflow.State = nameof(CaseLifecycleState.ReportSent);
        workflow.StateEnteredAtUtc = linkedAtUtc;
    }

    /// <summary>The Case's report is sent: the workflow row is Report sent.</summary>
    internal static bool ReportIsSent(CaseWorkflowEntity workflow) =>
        StateOf(workflow) == CaseLifecycleState.ReportSent;

    private static CaseLifecycleState StateOf(CaseWorkflowEntity workflow) =>
        Enum.Parse<CaseLifecycleState>(workflow.State);

    /// <summary>The committed link of a past work's evidence: the Case's state as it stands, unchanged.</summary>
    private static AutoLinkReportEvidenceResult AutoLinkLinkedOnPastWork(CaseWorkflowEntity workflow, Guid evidenceId) =>
        new(
            AutoLinkReportEvidenceDisposition.Linked,
            new AutoLinkedReportEvidence(
                workflow.CaseId,
                evidenceId,
                Enum.Parse<CaseLifecycleState>(workflow.State),
                workflow.Version,
                OfCurrentWork: false),
            null);

    /// <summary>The committed link of the current work's evidence: Report sent.</summary>
    private static AutoLinkReportEvidenceResult AutoLinkLinked(CaseWorkflowEntity workflow)
    {
        if (workflow.State != nameof(CaseLifecycleState.ReportSent)
            || workflow.ReportSentEvidenceId is not { } evidenceId
            || workflow.ReportSentEvidence is not { } evidence
            || evidence.Id != evidenceId
            || evidence.CaseId != workflow.CaseId)
        {
            throw new InvalidDataException(
                "The automatic report-evidence link did not produce a canonical association.");
        }

        return new(
            AutoLinkReportEvidenceDisposition.Linked,
            new(
                workflow.CaseId,
                evidenceId,
                CaseLifecycleState.ReportSent,
                workflow.Version),
            null);
    }

    private static IQueryable<CaseWorkflowEntity> AutoLinkWorkflowQuery(
        PegasusDbContext context,
        bool tracking)
    {
        var query = context.CaseWorkflows
            .Include(item => item.Case)
            .Include(item => item.ReportApproval)
            .Include(item => item.ReportSentEvidence);
        return tracking ? query : query.AsNoTracking();
    }


    /// <summary>
    /// Takes the Case's workflow (or Triage) row <c>UPDLOCK, HOLDLOCK</c> for
    /// the rest of the caller's transaction, so concurrent Case mutations
    /// serialize on it. One command: the Triage row is read only when the
    /// Case has no workflow row. A batch cannot be composed as a query, so it
    /// is sent as a command.
    /// </summary>
    internal static async Task AcquireWorkflowMutationLockAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (!context.Database.IsSqlServer())
        {
            return;
        }

        await context.Database.ExecuteSqlAsync($"""
            DECLARE @locked uniqueidentifier;
            SELECT @locked = [CaseId] FROM [CaseWorkflows] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId};
            IF @locked IS NULL
                SELECT @locked = [CaseId] FROM [Triage] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId};
            """, cancellationToken);
    }

    private static AutoLinkReportEvidenceResult AutoLinkNotLinked(string reasonCode) =>
        new(AutoLinkReportEvidenceDisposition.NotLinked, null, reasonCode);

    private static bool IsConcurrencyFailure(Exception exception) => exception switch
    {
        DbUpdateConcurrencyException => true,
        SqlException { Number: 1205 or 2601 or 2627 } => true,
        Exception { InnerException: { } innerException } =>
            IsConcurrencyFailure(innerException),
        _ => false
    };

    private readonly record struct ReportEvidenceLinkEvaluation(
        CaseReportSentEvidenceEntity? Evidence,
        string? ReasonCode,
        string? Message);

    private static IQueryable<CaseWorkflowEntity> WorkflowQuery(PegasusDbContext context, bool tracking)
    {
        var query = context.CaseWorkflows
            .Include(item => item.Case).ThenInclude(item => item.Principal)
            .Include(item => item.ReportApproval)
            .Include(item => item.ReportSentEvidence)
            .Include(item => item.DueWork);
        return tracking ? query : query.AsNoTracking();
    }


    /// <summary>
    /// A query act names the query, not the Case. The workflow row is locked
    /// before the act, and a replay of the same operation returns the Case as
    /// it stands. The lease and the expected version are not asked: a colleague
    /// editing the Case does not block the act, and the lease is left as it is.
    /// </summary>
    private async Task<CaseWorkflowRecord> ActOnQueryAsync(
        CaseQueryActRequest request,
        string eventType,
        Func<PegasusDbContext, CaseWorkflowEntity, CaseQueryEntity, DateTimeOffset, Task<string?>> apply,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await ActOnQueryAsync(
            request.QueryId,
            request.Actor,
            request.OperationKey,
            request,
            eventType,
            apply,
            cancellationToken);
    }

    private async Task<CaseWorkflowRecord> ActOnQueryAsync(
        Guid queryId,
        ActionActor actor,
        string operationKey,
        object request,
        string eventType,
        Func<PegasusDbContext, CaseWorkflowEntity, CaseQueryEntity, DateTimeOffset, Task<string?>> apply,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var caseId = await context.CaseQueries.AsNoTracking()
            .Where(item => item.Id == queryId)
            .Select(item => (Guid?)item.CaseId)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException($"Query '{queryId}' was not found.");
        await AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var key = operationKey.Trim();
        var hash = Hash($"{request.GetType().FullName}|{JsonSerializer.Serialize(request, request.GetType())}");
        if (await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
                item => item.CaseId == caseId && item.OperationKey == key && item.RequestHash == hash,
                cancellationToken))
        {
            var replayed = await WorkflowQuery(context, tracking: false)
                .SingleAsync(item => item.CaseId == caseId, cancellationToken);
            return Map(replayed);
        }

        if (await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
                item => item.CaseId == caseId && item.OperationKey == key,
                cancellationToken)
            || await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                item => item.CaseId == caseId && item.OperationKey == key,
                cancellationToken))
        {
            throw new CaseOperationConflictException(caseId, key);
        }

        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleAsync(item => item.CaseId == caseId, cancellationToken);
        var query = await context.CaseQueries
            .SingleAsync(item => item.Id == queryId, cancellationToken);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var now = timeProvider.GetUtcNow();
        var beforeVersion = workflow.Version;
        var beforeJson = CaseQueryLedger.SnapshotState(workflow);
        var reason = await apply(context, workflow, query, now);
        CaseMutationGuard.Advance(workflow);
        CaseQueryLedger.AddQueryHistory(
            context, workflow, beforeVersion, eventType, actor, key, hash, reason, now, beforeJson);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(workflow);
    }

    /// <summary>The query an earlier open with this operation key committed, or null when the key is new.</summary>
    private static async Task<Guid?> ReplayQueryAsync(
        PegasusDbContext context,
        Guid caseId,
        string operationKey,
        string hash,
        CancellationToken cancellationToken)
    {
        var replay = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == caseId && item.OperationKey == operationKey,
                cancellationToken);
        if (replay is null)
        {
            if (await context.CaseEditLeaseOperations.AsNoTracking().AnyAsync(
                    item => item.CaseId == caseId && item.OperationKey == operationKey,
                    cancellationToken))
            {
                throw new CaseOperationConflictException(caseId, operationKey);
            }

            return null;
        }

        if (!string.Equals(replay.RequestHash, hash, StringComparison.Ordinal))
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }

        return await context.CaseQueries.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.RaisedOperationKey == operationKey)
            .Select(item => (Guid?)item.Id)
            .SingleAsync(cancellationToken);
    }

    internal static async Task<CaseArchiveReadiness> LoadArchiveReadinessAsync(
        PegasusDbContext context,
        CaseEntity caseEntity,
        CancellationToken cancellationToken)
    {
        // A Case with an Audit work also needs its Audit's a. folder confirmed;
        // a standalone Audit keeps its files in its own Case folder.
        var hasAuditWork = await context.ActiveCaseWorks
            .AsNoTracking()
            .AnyAsync(
                item => item.CaseId == caseEntity.Id && item.Kind == CaseWorkKinds.Audit,
                cancellationToken);
        var isCustodyConfirmed =
            string.Equals(caseEntity.CustodyState, "confirmed", StringComparison.Ordinal)
            && (!hasAuditWork
                || (!string.IsNullOrWhiteSpace(caseEntity.AuditCustodyRemoteId)
                    && caseEntity.AuditCustodyConfirmedAtUtc is not null));
        var holdKey = EfCaseFolderHold.OperationKey(caseEntity.Id);
        var hasBlockingExternalWork = await context.ExternalWorkItems
            .AsNoTracking()
            .AnyAsync(
                item => (item.OperationKey == holdKey && item.State != "completed")
                    || (item.CaseId == caseEntity.Id
                    && ((item.Kind == ExternalWorkKinds.CreateCaseCustody
                            && item.State != "completed")
                        || (item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody
                            && item.State != "completed")
                        || (item.Kind == ExternalWorkKinds.VehicleLookup
                            && item.State != "completed"
                            && item.State != "failed")
                        // The automatic requests settle themselves on a closed
                        // Case and never hold up its archive.
                        || (item.Kind != ExternalWorkKinds.CreateCaseCustody
                            && item.Kind != ExternalWorkKinds.CreateAuditReferenceCustody
                            && item.Kind != ExternalWorkKinds.VehicleLookup
                            && item.Kind != ExternalWorkKinds.DashboardPhoto
                            && !EfAutomaticRequestStore.WorkKinds.Contains(item.Kind)))),
                cancellationToken);
        return new(isCustodyConfirmed, hasBlockingExternalWork);
    }


    private static async Task<CaseEditLeaseOperationEntity?> FindLeaseOperationAsync(
        PegasusDbContext context,
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        var replay = await context.CaseEditLeaseOperations.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.CaseId == caseId
                    && item.OperationKey == operationKey,
                cancellationToken);
        if (replay is null
            && await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
                item => item.CaseId == caseId
                    && item.OperationKey == operationKey,
                cancellationToken))
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }

        return replay;
    }

    private static void EnsureLeaseReplay(
        CaseEditLeaseOperationEntity replay,
        string operationKind,
        string requestHash,
        Guid caseId,
        string operationKey)
    {
        if (!string.Equals(replay.OperationKind, operationKind, StringComparison.Ordinal)
            || !HashesMatch(replay.RequestHash, requestHash))
        {
            throw new CaseOperationConflictException(caseId, operationKey);
        }
    }

    /// <summary>
    /// The retained plaintext token, only when it is the one the retained hash proves; anything
    /// else is unreadable and is never handed back.
    /// </summary>
    private static string? RetainedLeaseToken(CaseWorkflowEntity workflow) =>
        CaseMutationGuard.RetainedLeaseToken(workflow);

    private static CaseEditLease ReadLeaseReplayOrThrow(
        CaseWorkflowEntity workflow,
        CaseEditLeaseOperationEntity replay,
        ActionActor actor,
        string operationKey,
        DateTimeOffset now)
    {
        // The replay legitimately returns the retained plaintext token, but whether the lease is
        // still held is the one owner's question here as everywhere else.
        if (!CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, now)
            || workflow.EditLeaseToken is not
                { Length: CaseEditAuthority.LeaseTokenLength } token
            || workflow.EditLeaseTokenHash is not { } tokenHash)
        {
            throw new CaseEditLeaseExpiredException(workflow.CaseId, workflow.Version);
        }
        if (!CaseEditAuthority.IsHolder(
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                workflow.EditLeaseHolder,
                actor))
        {
            throw new CaseEditLeaseConflictException(workflow.CaseId, workflow.Version);
        }
        if (replay.ResultExpiresAtUtc is not { } resultExpiresAtUtc
            || resultExpiresAtUtc <= now
            || !HashesMatch(replay.ResultTokenHash, tokenHash)
            || !HashesMatch(tokenHash, Hash(token)))
        {
            throw new CaseOperationConflictException(workflow.CaseId, operationKey);
        }

        return new(
            workflow.CaseId,
            token,
            actor.SubjectId,
            replay.ResultVersion,
            resultExpiresAtUtc)
        {
            Generation = workflow.EditLeaseGeneration
        };
    }

    private static string LeaseOperationRequestHash(
        string operationKind,
        Guid caseId,
        long? expectedVersion,
        ActionActor actor,
        string operationKey,
        string? leaseToken,
        bool takeOver = false) =>
        Hash(JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            OperationKind = operationKind,
            CaseId = caseId,
            ExpectedVersion = expectedVersion,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = RolesJson(actor),
            OperationKey = operationKey,
            LeaseTokenHash = leaseToken is null ? null : Hash(leaseToken),
            TakeOver = takeOver
        }));

    private static void AddLeaseOperation(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string operationKind,
        string requestHash,
        DateTimeOffset completedAtUtc,
        long resultVersion,
        DateTimeOffset? resultExpiresAtUtc,
        string? resultTokenHash)
    {
        context.CaseEditLeaseOperations.Add(new()
        {
            CaseId = workflow.CaseId,
            Workflow = workflow,
            OperationKey = operationKey,
            OperationKind = operationKind,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = RolesJson(actor),
            CompletedAtUtc = completedAtUtc,
            ResultVersion = resultVersion,
            ResultExpiresAtUtc = resultExpiresAtUtc,
            ResultTokenHash = resultTokenHash
        });
    }

    private static bool HashesMatch(string? storedHash, string expectedHash)
    {
        if (storedHash is null || storedHash.Length != expectedHash.Length)
        {
            return false;
        }

        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(storedHash),
                Convert.FromHexString(expectedHash));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static void AddEvent(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        string requestHash,
        string eventType,
        long beforeVersion,
        long afterVersion,
        DateTimeOffset occurredAtUtc,
        string? beforeJson,
        string? afterJson) =>
        AddEvent(
            context,
            workflow,
            actor.Kind,
            actor.SubjectId,
            actor.Roles,
            actor.ViaConnector,
            operationKey,
            reason,
            requestHash,
            eventType,
            beforeVersion,
            afterVersion,
            occurredAtUtc,
            beforeJson,
            afterJson);

    private static void AddEvent(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActorKind actorKind,
        string actorSubjectId,
        IReadOnlyCollection<StaffRole> actorRoles,
        bool viaConnector,
        string operationKey,
        string reason,
        string requestHash,
        string eventType,
        long beforeVersion,
        long afterVersion,
        DateTimeOffset occurredAtUtc,
        string? beforeJson,
        string? afterJson)
    {
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actorKind.ToString(),
            ViaConnector = viaConnector,
            ActorSubjectId = actorSubjectId,
            ActorRolesJson = RolesJson(actorRoles),
            Reason = reason,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = afterVersion,
            ResultJson = afterJson
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = workflow.CaseId.ToString("D"),
            EventKind = eventType,
            ActorKind = actorKind.ToString(),
            ActorSubjectId = actorSubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                actorRoles.OrderBy(role => role).Select(role => role.ToString())),
            OccurredAtUtc = occurredAtUtc,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            PolicyVersion = "case-lifecycle-v1"
        });
    }

    private static CaseWorkflowRecord Map(CaseWorkflowEntity entity) => new(
        entity.CaseId,
        new CaseIdentity(
            entity.CaseId,
            entity.Case.Principal.Code,
            entity.Case.Year,
            entity.Case.Sequence,
            entity.Case.Reference,
            entity.Case.AuditReference),
        Enum.Parse<CaseLifecycleState>(entity.State),
        entity.AssignedEngineerId,
        entity.ReportApproval is null ? null : MapReportApproval(entity.ReportApproval),
        entity.ReportSentEvidence is null
            ? null
            : MapReportSentEvidence(entity.ReportSentEvidence),
        entity.DueWork is null ? null : Map(entity.DueWork, entity.Case.Reference),
        entity.ClosureOutcome is null
            ? null
            : Enum.Parse<CaseClosureOutcome>(entity.ClosureOutcome),
        entity.OriginalCaseId,
        entity.ReplacementCaseId,
        entity.Version)
    {
        Archive = MapArchive(entity),
        SignOffEngineerId = entity.SignOffEngineerId,
        CaseType = CaseTypeCodes.Parse(entity.Case.Type),
        AuditWorkflow = PrincipalAuditWorkflowPolicy.Parse(entity.Case.AuditWorkflow),
        GarageAuthorisedAtUtc = entity.GarageAuthorisedAtUtc,
        HeldAtUtc = entity.HeldAtUtc,
        HoldReviewOn = entity.HoldReviewOn,
        HoldReason = entity.HoldReason,
        HoldAwaitsRepairInvoice = entity.HoldAwaitsRepairInvoice,
        StateEnteredAtUtc = entity.StateEnteredAtUtc,
        HasOpenQuery = entity.HasOpenQuery,
        IsUrgent = entity.IsUrgent
    };
    internal static ReportApprovalEvidence MapReportApproval(CaseReportApprovalEntity approval) => new(
        approval.Id,
        approval.ArtifactIdentity,
        approval.ArtifactSha256,
        Actor(
            approval.ApprovedByKind,
            approval.ApprovedBySubjectId,
            approval.ApprovedByRolesJson),
        approval.ApprovedAtUtc);

    private static CaseArchive? MapArchive(CaseWorkflowEntity entity)
    {
        if (entity.ArchivedAtUtc is not { } archivedAtUtc)
        {
            return null;
        }
        if (entity.ArchivedByKind is null
            || entity.ArchivedBySubjectId is null
            || entity.ArchivedByRolesJson is null
            || entity.ArchiveReason is null)
        {
            throw new InvalidDataException(
                "The archived case is missing its attributable archive metadata.");
        }

        return new(
            archivedAtUtc,
            Actor(
                entity.ArchivedByKind,
                entity.ArchivedBySubjectId,
                entity.ArchivedByRolesJson),
            entity.ArchiveReason);
    }

    private static CaseWorkflowHistoryValue HistoryValue(
        CaseWorkflowEntity entity) => new(
            entity.State,
            entity.PreHoldState,
            entity.AssignedEngineerId,
            entity.SignOffEngineerId,
            entity.ReportApprovalId,
            entity.ReportSentEvidenceId,
            entity.ClosureOutcome,
            entity.HasOpenQuery,
            entity.IsUrgent,
            entity.ArchivedAtUtc,
            entity.ArchivedBySubjectId,
            entity.ArchiveReason,
            entity.Version,
            entity.GarageAuthorisedAtUtc);

    internal static ApprovedMailboxReportSentEvidence? MapReportSentEvidence(
        CaseReportSentEvidenceEntity entity)
    {
        if (string.Equals(
                entity.DiscoveredByKind,
                "LegacyUnverified",
                StringComparison.Ordinal))
        {
            return null;
        }

        if (entity.LinkedAtUtc is not { } linkedAtUtc
            || entity.LinkedByKind is null
            || entity.LinkedBySubjectId is null
            || entity.LinkedByRolesJson is null)
        {
            throw new InvalidDataException(
                "Case report-sent evidence is missing its authoritative link metadata.");
        }

        return new(
            entity.Id,
            entity.MailboxIdentity,
            entity.SentFolderIdentity,
            entity.ImmutableItemIdentity,
            entity.InternetMessageIdentity,
            entity.ConversationIdentity,
            entity.ReplyChainIdentity,
            entity.SourceOccurrenceIdentity,
            entity.SourceSha256,
            entity.MimeSha256,
            entity.SentAtUtc,
            entity.DiscoveredAtUtc,
            DiscoveryActor(entity.DiscoveredByKind, entity.DiscoveredBySubjectId),
            linkedAtUtc,
            LinkActor(entity.LinkedByKind, entity.LinkedBySubjectId, entity.LinkedByRolesJson));
    }

    /// <summary>
    /// Maps due work when the query loaded the case behind it.
    /// </summary>
    private static CaseDueWork Map(CaseDueWorkEntity entity) =>
        Map(entity, entity.Workflow.Case.Reference);

    private static CaseDueWork Map(CaseDueWorkEntity entity, string reference) => new(
        entity.CaseId,
        reference,
        entity.MissingMaterialReason,
        entity.DueBy,
        Enum.Parse<CaseDueWorkState>(entity.State),
        entity.NextChaseAtUtc,
        entity.HeldAtUtc,
        entity.RemainingChaseIntervalTicks is null ? null : TimeSpan.FromTicks(entity.RemainingChaseIntervalTicks.Value),
        entity.MostRecentChannel,
        entity.MostRecentOutcome,
        entity.MostRecentNote,
        entity.Version);

    private static ActionActor DiscoveryActor(string kind, string subjectId) => kind switch
    {
        nameof(ActorKind.SystemWorker) => ActionActor.SystemWorker(subjectId),
        _ => throw new InvalidDataException(
            "Case report-sent evidence contains an unsupported discovery actor.")
    };

    private static ActionActor LinkActor(string kind, string subjectId, string rolesJson)
    {
        if (kind == nameof(ActorKind.SystemWorker))
        {
            var roles = JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? [];
            if (roles.Length != 0)
            {
                throw new InvalidDataException(
                    "System-worker report-evidence linkage cannot contain staff roles.");
            }

            return ActionActor.SystemWorker(subjectId);
        }

        return Actor(kind, subjectId, rolesJson);
    }

    /// <summary>
    /// The staff member or the Automation Actor who approved, archived or linked:
    /// both perform casework, so a row either recorded reads back.
    /// </summary>
    private static ActionActor Actor(string kind, string subjectId, string rolesJson)
    {
        if (kind == nameof(ActorKind.Automation) && !string.IsNullOrWhiteSpace(subjectId))
        {
            return ActionActor.Automation(subjectId);
        }
        if (kind != nameof(ActorKind.Staff) || !Guid.TryParse(subjectId, out var staffId))
        {
            throw new InvalidOperationException("Workflow evidence contains an unsupported actor identity.");
        }
        return ActionActor.Staff(staffId, JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? []);
    }

    private sealed record CaseWorkflowHistoryValue(
        string State,
        string? PreHoldState,
        Guid? AssignedEngineerId,
        Guid? SignOffEngineerId,
        Guid? ReportApprovalId,
        Guid? ReportSentEvidenceId,
        string? ClosureOutcome,
        bool HasOpenQuery,
        bool IsUrgent,
        DateTimeOffset? ArchivedAtUtc,
        string? ArchivedBySubjectId,
        string? ArchiveReason,
        long Version,
        // Left out of every Case's history that never authorised a garage.
        [property: System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        DateTimeOffset? GarageAuthorisedAtUtc = null);

    private static string RolesJson(ActionActor actor) => RolesJson(actor.Roles);

    private static string RolesJson(IEnumerable<StaffRole> roles) => JsonSerializer.Serialize(roles.OrderBy(role => role));

    private static string ManualChaseHistoryDetail(
        string channel,
        string targetPartyOrAddress,
        string outcome,
        string? note)
    {
        var detail = $"{channel.Trim()} to {targetPartyOrAddress.Trim()}: {outcome.Trim()}";
        return string.IsNullOrWhiteSpace(note)
            ? detail
            : $"{detail} — {note.Trim()}";
    }

    private static string RequestHash<T>(T request) => Hash(JsonSerializer.Serialize(request));
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
