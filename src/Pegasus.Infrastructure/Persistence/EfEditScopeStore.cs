using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one persistence owner for Triage, Image Intake and Unidentified edit scopes. Individual
/// record stores call <see cref="RequireAsync"/> and <see cref="Complete"/> inside
/// their existing mutation transaction; that makes the version, ownership and
/// mutation decision inseparable. A scope also holds the one request to edit standing
/// against it, raised and answered here as a Case lease's is.
/// </summary>
public sealed class EfEditScopeStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    ICaseEditSignal signal) : IEditScopeLeases, IEditScopeRequests
{
    public async Task<EditScopeSnapshot?> GetActiveAsync(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ValidateScope(scopeKind, recordId, actor);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await FindAsync(context, scopeKind, recordId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (scope is null || !EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now))
        {
            return null;
        }

        return new(
            scopeKind,
            recordId,
            ParseHolderKind(scope.HolderKind),
            scope.Holder,
            scope.ExpectedVersion,
            scope.ExpiresAtUtc);
    }

    /// <summary>
    /// Claims, resumes or takes over the record's scope as <see cref="EditScopeAuthority.RequireClaim"/>
    /// decides, at the record's current version. A claim replayed with the operation key and
    /// details of the claim that issued the retained scope returns its token and writes nothing;
    /// the claim that last issued or resumed the scope is the one a replay matches.
    /// </summary>
    public async Task<EditScopeLease> ClaimAsync(
        ClaimEditScopeRequest request,
        CancellationToken cancellationToken)
    {
        ValidateClaim(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var scope = await FindForUpdateAsync(context, request.ScopeKind, request.RecordId, cancellationToken);
        var currentVersion = await GetCurrentVersionAsync(
            context, request.ScopeKind, request.RecordId, cancellationToken, requireEditable: true);
        if (currentVersion is null)
        {
            throw new KeyNotFoundException($"{request.ScopeKind} '{request.RecordId}' was not found.");
        }

        var requestHash = ClaimRequestHash(request);
        var holderKind = ParseHolderKind(scope?.HolderKind);
        if (scope is not null && string.Equals(scope.ClaimRequestHash, requestHash, StringComparison.Ordinal))
        {
            EditScopeAuthority.RequireReplay(
                request.ScopeKind, request.RecordId, request.Actor, holderKind, scope.Holder,
                scope.ExpiresAtUtc, now);
            var replayed = RetainedToken(scope)
                ?? throw new EditScopeExpiredException(request.ScopeKind, request.RecordId);
            return Lease(scope, request.ScopeKind, replayed);
        }

        EditScopeAuthority.RequireVersion(
            request.ScopeKind, request.RecordId, currentVersion.Value, request.ExpectedVersion);
        var claim = EditScopeAuthority.RequireClaim(
            request.ScopeKind,
            request.RecordId,
            request.Actor,
            request.TakeOver,
            holderKind,
            scope?.Holder,
            scope?.ExpiresAtUtc,
            now,
            scope is null ? null : RetainedRequest(scope),
            request.ResumeOwn);
        // The scope's lock waited for any link in flight. One that committed is about to close the
        // record, so no edit begins on it; an edit already open refused the link instead.
        if (claim != EditScopeClaim.Resume
            && await AwaitsClosureByLinkAsync(context, request.ScopeKind, request.RecordId, now, cancellationToken))
        {
            throw new EditScopeVersionConflictException(
                request.ScopeKind, request.RecordId, request.ExpectedVersion, currentVersion.Value);
        }

        // Only a scope taken from a colleague is history; the holder resuming their own is not.
        if (claim == EditScopeClaim.TakeOver)
        {
            var reason = await TakeOverHistoryReasonAsync(
                context, holderKind, scope!.Holder, cancellationToken);
            await AddHolderHistoryAsync(
                context, request.ScopeKind, request.RecordId, request.Actor, reason, request.OperationKey,
                Hash($"{request.ScopeKind}|{request.RecordId:D}|{request.ExpectedVersion}|{request.Actor.SubjectId}|{request.OperationKey}"),
                now, cancellationToken);
        }

        // A request is addressed to one holder's session: only the holder resuming their own
        // scope leaves it standing; a claim after the scope lapsed or one that changes the
        // holder ends it.
        if (claim != EditScopeClaim.Resume && scope is not null)
        {
            ClearRequest(scope);
        }

        // A resumed scope keeps its token and generation. A retained token its hash cannot prove
        // is never handed back, so that resume issues a new one, as a claim does.
        var token = claim == EditScopeClaim.Resume ? RetainedToken(scope!) : null;
        if (scope is null)
        {
            scope = new EditScopeEntity
            {
                ScopeKind = ToCode(request.ScopeKind),
                RecordId = request.RecordId,
                HolderKind = request.Actor.Kind.ToString(),
                Holder = request.Actor.SubjectId,
                TokenHash = string.Empty
            };
            context.Set<EditScopeEntity>().Add(scope);
        }

        if (token is null)
        {
            token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            scope.Generation = checked(scope.Generation + 1);
        }

        scope.HolderKind = request.Actor.Kind.ToString();
        scope.Holder = request.Actor.SubjectId;
        scope.Token = token;
        scope.TokenHash = Hash(token);
        scope.ClaimRequestHash = requestHash;
        scope.ExpectedVersion = currentVersion.Value;
        scope.ExpiresAtUtc = now.Add(EditScopeAuthority.Duration);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        signal.Raise(request.RecordId);
        return Lease(scope, request.ScopeKind, token);
    }

    /// <summary>
    /// Asks the member of staff holding the record's scope to hand it over, as a
    /// Case lease's holder is asked. The caller's own request sent again answers its state:
    /// the scope it was handed, the request still being asked, or the refusal.
    /// </summary>
    public async Task<EditScopeRequestRaised> RaiseRequestAsync(
        RaiseEditScopeRequestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.ScopeKind, request.RecordId, request.Actor);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var scope = await FindForUpdateAsync(context, request.ScopeKind, request.RecordId, cancellationToken);
        var currentVersion = await GetCurrentVersionAsync(
            context, request.ScopeKind, request.RecordId, cancellationToken, requireEditable: true)
            ?? throw new KeyNotFoundException($"{request.ScopeKind} '{request.RecordId}' was not found.");
        EditScopeAuthority.RequireVersion(
            request.ScopeKind, request.RecordId, currentVersion, request.ExpectedVersion);

        var now = timeProvider.GetUtcNow();
        var operationKey = request.OperationKey.Trim();
        var holderKind = ParseHolderKind(scope?.HolderKind);
        var isLive = scope is not null && EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now);
        var retained = scope is null ? null : RetainedRequest(scope);

        if (scope is not null
            && retained is not null
            && CaseEditAuthority.IsRequester(retained, request.Actor)
            && string.Equals(scope.EditRequestOperationKey, operationKey, StringComparison.Ordinal))
        {
            if (retained.Answer == CaseEditRequestAnswer.Accepted
                && isLive
                && EditScopeAuthority.IsHolder(holderKind, scope.Holder, request.Actor)
                && RetainedToken(scope) is { } handedToken)
            {
                return new(
                    CaseEditRequestOutcome.Accepted, retained, Lease(scope, request.ScopeKind, handedToken));
            }

            var stands = CaseEditAuthority.RequestStands(
                retained, holderKind, scope.Holder, scope.ExpiresAtUtc, now);
            if (retained.Answer is null && stands)
            {
                return new(CaseEditRequestOutcome.Pending, retained, null);
            }

            if (retained.Answer == CaseEditRequestAnswer.Declined && stands)
            {
                throw new EditScopeRequestRefusedException(
                    request.ScopeKind, request.RecordId, CaseEditRequestRefusal.Declined);
            }
        }

        if (scope is null || !isLive)
        {
            return new(CaseEditRequestOutcome.Free, null, null);
        }

        if (EditScopeAuthority.IsHolder(holderKind, scope.Holder, request.Actor))
        {
            return new(
                CaseEditRequestOutcome.Held,
                null,
                RetainedToken(scope) is { } ownToken ? Lease(scope, request.ScopeKind, ownToken) : null);
        }

        if (holderKind == ActorKind.Automation)
        {
            return new(CaseEditRequestOutcome.AutomationHeld, null, null);
        }

        if (!CaseEditAuthority.CanRequest(holderKind, scope.Holder, scope.ExpiresAtUtc, request.Actor, now))
        {
            throw new EditScopeConflictException(request.ScopeKind, request.RecordId);
        }

        // One request stands per scope: another editor's request is refused while the holder is
        // still being asked; one the holder never answered gives way to the next.
        if (retained is not null
            && !CaseEditAuthority.IsRequester(retained, request.Actor)
            && CaseEditAuthority.IsRequestPending(retained.RequestedAtUtc, retained.Answer, now)
            && CaseEditAuthority.RequestStands(retained, holderKind, scope.Holder, scope.ExpiresAtUtc, now))
        {
            throw new EditScopeRequestRefusedException(
                request.ScopeKind, request.RecordId, CaseEditRequestRefusal.AlreadyAsked);
        }

        // The hand-over is history under the request's own key, which the record holds once.
        await RequireUnusedHistoryKeyAsync(
            context, request.ScopeKind, request.RecordId, operationKey, cancellationToken);

        scope.EditRequestId = Guid.NewGuid();
        scope.EditRequesterKind = request.Actor.Kind.ToString();
        scope.EditRequester = request.Actor.SubjectId;
        scope.EditRequestHolder = scope.Holder;
        scope.EditRequestOperationKey = operationKey;
        scope.EditRequestedAtUtc = now;
        scope.EditRequestAnswer = null;
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        signal.Raise(request.RecordId);
        return new(CaseEditRequestOutcome.Pending, RetainedRequest(scope), null);
    }

    /// <summary>
    /// The holder answers with their own scope's token, from any of their windows: decline ends
    /// the matter, accept hands the scope to the requester in this one transaction (a new token,
    /// the hand-over in the record's history). The requester withdraws without a token.
    /// </summary>
    public async Task AnswerRequestAsync(
        AnswerEditScopeRequestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.ScopeKind, request.RecordId, request.Actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var scope = await FindForUpdateAsync(context, request.ScopeKind, request.RecordId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var retained = scope is null ? null : RetainedRequest(scope);
        if (scope is null || retained is null || retained.Id != request.RequestId || retained.Answer is not null)
        {
            throw new EditScopeExpiredException(request.ScopeKind, request.RecordId);
        }

        if (request.Answer == CaseEditRequestAnswer.Withdrawn)
        {
            if (!CaseEditAuthority.IsRequester(retained, request.Actor))
            {
                throw new EditScopeConflictException(request.ScopeKind, request.RecordId);
            }

            scope.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Withdrawn);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            signal.Raise(request.RecordId);
            return;
        }

        // The holder answers with their own scope; a holder whose scope lapsed with nobody
        // claiming since still carries on, as for any write.
        Require(scope, request.ScopeKind, request.RecordId, request.Actor, request.LeaseToken, now);
        var holderKind = ParseHolderKind(scope.HolderKind);
        if (!CaseEditAuthority.CanAnswer(retained, holderKind, scope.Holder, request.Actor))
        {
            throw new EditScopeExpiredException(request.ScopeKind, request.RecordId);
        }

        if (request.Answer == CaseEditRequestAnswer.Declined)
        {
            scope.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Declined);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            signal.Raise(request.RecordId);
            return;
        }

        await RequireNotLapsedOntoLinkAsync(context, scope, request.ScopeKind, now, cancellationToken);
        var requesterKind = retained.RequesterKind
            ?? throw new InvalidDataException("The retained edit request has no requester kind.");
        var requester = await ResolveHolderAsync(context, requesterKind, retained.Requester, cancellationToken);
        var requestOperationKey = scope.EditRequestOperationKey
            ?? throw new InvalidDataException("The retained edit request has no operation key.");
        var requestHash = Hash(JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            OperationKind = "hand-over",
            ScopeKind = ToCode(request.ScopeKind),
            request.RecordId,
            RequestId = retained.Id,
            RequesterKind = requesterKind.ToString(),
            retained.Requester,
            Holder = request.Actor.SubjectId
        }));
        var recordVersion = await AddHolderHistoryAsync(
            context, request.ScopeKind, request.RecordId, request.Actor, requester.HandOverHistoryReason,
            requestOperationKey, requestHash, now, cancellationToken);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        scope.HolderKind = requesterKind.ToString();
        scope.Holder = retained.Requester;
        scope.Token = token;
        scope.TokenHash = Hash(token);
        scope.ClaimRequestHash = requestHash;
        scope.Generation = checked(scope.Generation + 1);
        scope.ExpectedVersion = recordVersion;
        scope.ExpiresAtUtc = now.Add(EditScopeAuthority.Duration);
        scope.EditRequestAnswer = CaseMutationGuard.AnswerCode(CaseEditRequestAnswer.Accepted);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        signal.Raise(request.RecordId);
    }

    public async Task<EditScopeRequestView> ReadRequestAsync(
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ValidateScope(scopeKind, recordId, actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var version = await GetCurrentVersionAsync(context, scopeKind, recordId, cancellationToken)
            ?? throw new KeyNotFoundException($"{scopeKind} '{recordId}' was not found.");
        var scope = await context.Set<EditScopeEntity>().AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ScopeKind == ToCode(scopeKind) && item.RecordId == recordId,
                cancellationToken);
        var now = timeProvider.GetUtcNow();
        var isLive = scope is not null && EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now);
        var holderKind = ParseHolderKind(scope?.HolderKind);
        var request = scope is null ? null : RetainedRequest(scope);
        var pending = request is not null
            && CaseEditAuthority.IsRequestPending(request.RequestedAtUtc, request.Answer, now);
        var ownLease = isLive
            && EditScopeAuthority.IsHolder(holderKind, scope!.Holder, actor)
            && RetainedToken(scope) is { } token
                ? Lease(scope, scopeKind, token)
                : null;
        var stamp = Hash(JsonSerializer.Serialize(new
        {
            HolderKind = holderKind?.ToString(),
            Holder = isLive ? scope!.Holder : null,
            Generation = scope?.Generation,
            RequestId = request?.Id,
            Answer = request?.Answer?.ToString(),
            Pending = pending
        }));
        return new(
            stamp,
            version,
            isLive ? holderKind : null,
            isLive ? scope!.Holder : null,
            isLive,
            isLive ? scope!.ExpiresAtUtc : null,
            request,
            pending,
            ownLease);
    }

    private static CaseEditRequestSnapshot? RetainedRequest(EditScopeEntity scope)
    {
        if (scope.EditRequestId is not { } id
            || scope.EditRequester is null
            || scope.EditRequestHolder is null
            || scope.EditRequestedAtUtc is not { } requestedAtUtc)
        {
            return null;
        }

        return new(
            id,
            ParseHolderKind(scope.EditRequesterKind),
            scope.EditRequester,
            scope.EditRequestHolder,
            requestedAtUtc,
            scope.EditRequestAnswer switch
            {
                null => null,
                "accepted" => CaseEditRequestAnswer.Accepted,
                "declined" => CaseEditRequestAnswer.Declined,
                "withdrawn" => CaseEditRequestAnswer.Withdrawn,
                var code => throw new InvalidDataException($"An unrecognized edit request answer '{code}' is retained.")
            });
    }

    private static void ClearRequest(EditScopeEntity scope)
    {
        scope.EditRequestId = null;
        scope.EditRequesterKind = null;
        scope.EditRequester = null;
        scope.EditRequestHolder = null;
        scope.EditRequestOperationKey = null;
        scope.EditRequestedAtUtc = null;
        scope.EditRequestAnswer = null;
    }

    /// <summary>
    /// Extends the holder's scope, and picks up a holder's lapsed scope nobody claimed since,
    /// as a Case heartbeat does, unless a link made meanwhile is about to close the record.
    /// </summary>
    public async Task<EditScopeLease> HeartbeatAsync(
        HeartbeatEditScopeRequest request,
        CancellationToken cancellationToken)
    {
        ValidateHeartbeat(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var scope = await FindForUpdateAsync(context, request.ScopeKind, request.RecordId, cancellationToken, renewing: true);
        Require(scope, request.ScopeKind, request.RecordId, request.Actor, request.LeaseToken, now);
        await RequireNotLapsedOntoLinkAsync(context, scope!, request.ScopeKind, now, cancellationToken);
        scope!.ExpiresAtUtc = now.Add(EditScopeAuthority.Duration);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(
            request.ScopeKind,
            request.RecordId,
            request.LeaseToken,
            request.Actor.SubjectId,
            scope.ExpectedVersion,
            scope.ExpiresAtUtc)
        {
            Generation = scope.Generation
        };
    }

    public async Task ReleaseAsync(
        ReleaseEditScopeRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRelease(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var scope = await FindForUpdateAsync(context, request.ScopeKind, request.RecordId, cancellationToken);
        Require(scope, request.ScopeKind, request.RecordId, request.Actor, request.LeaseToken,
            timeProvider.GetUtcNow());
        context.Remove(scope!);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        signal.Raise(request.RecordId);
    }

    public async Task RequireMaterialFreeAsync(
        IReadOnlyCollection<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receiptIds);
        ArgumentNullException.ThrowIfNull(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await RequireNoColleagueEditAsync(
            context, receiptIds, actor, timeProvider.GetUtcNow(), cancellationToken);
    }

    /// <summary>
    /// The open or closed records received material stands on: an Unidentified item by its receipt or
    /// its upload group, a Vehicle images record by its origin receipt or its group. A link reads them
    /// first, to lock their scopes in one order.
    /// </summary>
    internal static async Task<IReadOnlyList<(EditScopeKind ScopeKind, Guid RecordId)>> MaterialRecordsAsync(
        PegasusDbContext context, IReadOnlyCollection<Guid> receiptIds, CancellationToken cancellationToken)
    {
        var receiptOrigin = nameof(UnidentifiedOriginKind.Receipt);
        var groupOrigin = nameof(UnidentifiedOriginKind.SubmissionGroup);
        var groups = MaterialGroups(context, receiptIds);
        var items = await context.UnidentifiedItems.AsNoTracking()
            .Where(item => (item.OriginKind == receiptOrigin && receiptIds.Contains(item.OriginId))
                || (item.OriginKind == groupOrigin && groups.Contains(item.OriginId)))
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        var images = await context.ImageIntakes.AsNoTracking()
            .Where(record => receiptIds.Contains(record.OriginReceiptId)
                || (record.SubmissionGroupId != null && groups.Contains(record.SubmissionGroupId.Value)))
            .Select(record => record.Id)
            .ToListAsync(cancellationToken);
        return
        [
            .. images.Order().Select(id => (EditScopeKind.ImageIntake, id)),
            .. items.Order().Select(id => (EditScopeKind.Unidentified, id))
        ];
    }

    /// <summary>
    /// <see cref="IEditScopeLeases.RequireMaterialFreeAsync"/> inside a link's own transaction, before
    /// it writes. Each record's scope is read as a claim reads it and stays locked until the link ends,
    /// so an Edit pressed meanwhile waits for the link and then meets it
    /// (<see cref="AwaitsClosureByLinkAsync"/>). An item is locked before its scope, the order its
    /// own transitions take the two in.
    /// </summary>
    internal static async Task RequireMaterialFreeAsync(
        PegasusDbContext context,
        IReadOnlyList<(EditScopeKind ScopeKind, Guid RecordId)> records,
        IReadOnlyCollection<Guid> receiptIds,
        ActionActor actor,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var colleagueHolds = false;
        foreach (var (scopeKind, recordId) in records)
        {
            if (scopeKind == EditScopeKind.Unidentified)
            {
                _ = await EfUnidentifiedStore.LockItemAsync(context, recordId, cancellationToken);
            }
            var scope = await FindForUpdateAsync(context, scopeKind, recordId, cancellationToken);
            colleagueHolds |= scope is not null
                && EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, nowUtc)
                && !EditScopeAuthority.IsHolder(ParseHolderKind(scope.HolderKind), scope.Holder, actor);
        }

        if (colleagueHolds)
        {
            // A scope can outlive its record's closing, which refuses nothing.
            await RequireNoColleagueEditAsync(context, receiptIds, actor, nowUtc, cancellationToken);
        }
    }

    private static async Task RequireNoColleagueEditAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> receiptIds,
        ActionActor actor,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var itemKind = ToCode(EditScopeKind.Unidentified);
        var imagesKind = ToCode(EditScopeKind.ImageIntake);
        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var open = nameof(UnidentifiedState.Open);
        var receiptOrigin = nameof(UnidentifiedOriginKind.Receipt);
        var groupOrigin = nameof(UnidentifiedOriginKind.SubmissionGroup);
        var actorKind = actor.Kind.ToString();
        var groups = MaterialGroups(context, receiptIds);
        var held = await context.Set<EditScopeEntity>().AsNoTracking()
            .Where(scope => scope.ExpiresAtUtc > nowUtc
                && (scope.HolderKind != actorKind || scope.Holder != actor.SubjectId)
                && ((scope.ScopeKind == itemKind
                        && context.UnidentifiedItems.Any(item => item.Id == scope.RecordId
                            && item.State == open
                            && ((item.OriginKind == receiptOrigin && receiptIds.Contains(item.OriginId))
                                || (item.OriginKind == groupOrigin && groups.Contains(item.OriginId)))))
                    || (scope.ScopeKind == imagesKind
                        && context.ImageIntakes.Any(images => images.Id == scope.RecordId
                            && images.LifecycleState == awaiting
                            && (receiptIds.Contains(images.OriginReceiptId)
                                || (images.SubmissionGroupId != null
                                    && groups.Contains(images.SubmissionGroupId.Value)))))))
            .Select(scope => new { scope.ScopeKind, scope.RecordId })
            .FirstOrDefaultAsync(cancellationToken);
        if (held is not null)
        {
            throw new EditScopeConflictException(
                held.ScopeKind == itemKind ? EditScopeKind.Unidentified : EditScopeKind.ImageIntake, held.RecordId);
        }
    }

    // The upload groups the receipts were submitted in.
    private static IQueryable<Guid> MaterialGroups(PegasusDbContext context, IReadOnlyCollection<Guid> receiptIds) =>
        from work in context.IntakeWorkItems
        join member in context.IntakeSubmissionGroupMembers on work.StagedReceiptId equals member.StagedReceiptId
        where work.ProcessedReceiptId != null && receiptIds.Contains(work.ProcessedReceiptId.Value)
        select member.GroupId;

    /// <summary>
    /// Refuses to bring a lapsed scope back to life once a link is about to close the record. A live
    /// scope refuses the link itself; a lapsed one lets it through, so its holder's edit has ended.
    /// </summary>
    private static async Task RequireNotLapsedOntoLinkAsync(
        PegasusDbContext context,
        EditScopeEntity scope,
        EditScopeKind scopeKind,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now)
            && await AwaitsClosureByLinkAsync(context, scopeKind, scope.RecordId, now, cancellationToken))
        {
            throw new EditScopeExpiredException(scopeKind, scope.RecordId);
        }
    }

    /// <summary>
    /// Whether a committed link is about to close the record: the item's material is linked to a Case
    /// (<see cref="ItemAwaitsResolutionByLinkAsync"/>), or staff linked the record's pictures to one and
    /// the merge is owed. The link commits before the item is resolved and the pictures are merged, so
    /// an edit begun in between would be closed under its holder. A manual upload staff have linked in
    /// part is not: it waits for their remaining links
    /// (<see cref="ImageIntakeCasePairing.AwaitsStaffCompletion"/>), and is edited as before. Nor is a
    /// record whose latest link is older than an edit lasts (<see cref="IsAboutToClose"/>).
    /// </summary>
    private static async Task<bool> AwaitsClosureByLinkAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (scopeKind == EditScopeKind.Unidentified)
        {
            return await ItemAwaitsResolutionByLinkAsync(context, recordId, now, cancellationToken);
        }
        if (scopeKind != EditScopeKind.ImageIntake)
        {
            return false;
        }

        var staff = nameof(ActorKind.Staff);
        var linked = await (
            from images in context.ImageIntakes.AsNoTracking()
            join link in context.IntakeManualAssociations.AsNoTracking()
                on images.OriginReceiptId equals link.IntakeReceiptId
            where images.Id == recordId && link.IsActive && link.ActorKind == staff
            select new { images.OriginReceiptId, images.SubmissionGroupId, images.SourceChannel, link.CaseId })
            .SingleOrDefaultAsync(cancellationToken);
        if (linked is null)
        {
            return false;
        }

        var pictures = await EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync(
            context, linked.OriginReceiptId, linked.SubmissionGroupId, cancellationToken);
        var links = await context.IntakeManualAssociations.AsNoTracking()
            .Where(link => pictures.Contains(link.IntakeReceiptId))
            .Select(link => new { link.CaseId, link.IsActive, link.LinkedAtUtc })
            .ToListAsync(cancellationToken);
        return links.All(link => link.IsActive && link.CaseId == linked.CaseId)
            && links.Any(link => IsAboutToClose(link.LinkedAtUtc, now))
            && !ImageIntakeCasePairing.AwaitsStaffCompletion(
                EfIntakeReceiptStore.ParseSourceChannel(linked.SourceChannel),
                staffStarted: true,
                everyMemberLinked: links.Count == pictures.Count);
    }

    /// <summary>
    /// A link closes its record within moments, or something stopped it: the request ended before the
    /// item was resolved, or the merge waits for its Case's editor. The record is held for the closure
    /// no longer than an edit lasts, so nothing that stops one keeps staff out of the record.
    /// </summary>
    private static bool IsAboutToClose(DateTimeOffset linkedAtUtc, DateTimeOffset now) =>
        linkedAtUtc.Add(EditScopeAuthority.Duration) > now;

    /// <summary>
    /// Whether <see cref="ReconcileUnidentifiedDestinations"/> is about to resolve the open item for a
    /// link of its material, by that owner's own tests: an upload's item waits for every member's work
    /// to complete, so one whose member failed is not resolved for its links and stays open to an edit.
    /// An item reopened after the link was made is edited too, because somebody chose to open it again;
    /// the sweep resolves it once more when it reaches it, and that ends the edit.
    /// </summary>
    private static async Task<bool> ItemAwaitsResolutionByLinkAsync(
        PegasusDbContext context, Guid itemId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var open = nameof(UnidentifiedState.Open);
        var item = await context.UnidentifiedItems.AsNoTracking()
            .Where(row => row.Id == itemId && row.State == open)
            .Select(row => new { row.OriginKind, row.OriginId })
            .SingleOrDefaultAsync(cancellationToken);
        if (item is null)
        {
            return false;
        }

        Guid[] receiptIds = [item.OriginId];
        if (item.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup))
        {
            var expected = await context.IntakeSubmissionGroups.AsNoTracking()
                .Where(group => group.Id == item.OriginId).Select(group => group.ExpectedMemberCount)
                .SingleOrDefaultAsync(cancellationToken);
            var works = await (
                from member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                join work in context.IntakeWorkItems.AsNoTracking()
                    on member.StagedReceiptId equals work.StagedReceiptId
                where member.GroupId == item.OriginId
                select new { work.State, work.ProcessedReceiptId })
                .ToListAsync(cancellationToken);
            var members = works.Select(work => new SubmissionGroupMemberWork(
                QueuedIntakeStatusKinds.FromWorkState(EfIntakeWorkStore.ParseState(work.State)),
                work.ProcessedReceiptId)).ToArray();
            if (!ReconcileUnidentifiedDestinations.EveryMemberProcessed(expected, members))
            {
                return false;
            }
            receiptIds = [.. members.Select(member => member.ProcessedReceiptId!.Value)];
        }

        var current = (await CurrentIntakeAssociations.ReadAsync(context, receiptIds, cancellationToken)).Current;
        if (ReconcileUnidentifiedDestinations.CommonCase(
                [.. receiptIds.Select(id => current.GetValueOrDefault(id)?.CaseId)]) is null)
        {
            return false;
        }

        var linkedAtUtc = await context.IntakeManualAssociations.AsNoTracking()
            .Where(link => receiptIds.Contains(link.IntakeReceiptId) && link.IsActive)
            .MaxAsync(link => (DateTimeOffset?)link.LinkedAtUtc, cancellationToken);
        if (linkedAtUtc is not { } latestLinkAtUtc || !IsAboutToClose(latestLinkAtUtc, now))
        {
            return false;
        }

        // The resolver reopens an item itself, to move it to its next destination; that is no
        // decision to keep it open.
        var reopened = await context.Set<UnidentifiedHistoryEntity>().AsNoTracking().AnyAsync(
            entry => entry.UnidentifiedItemId == itemId
                && entry.PreviousState == nameof(UnidentifiedState.Resolved)
                && entry.NewState == open
                && entry.OccurredAtUtc >= latestLinkAtUtc
                && !(entry.ActorKind == nameof(ActorKind.Automation)
                    && entry.ActorSubjectId == ReconcileUnidentifiedDestinations.AutomationActorId),
            cancellationToken);
        return !reopened;
    }

    /// <summary>
    /// Lets an account-administration transaction clear scopes before its own
    /// <c>SaveChanges</c>, so disabling or revoking a staff account cannot
    /// leave a scope committed after the account change.
    /// </summary>
    internal static async Task ClearForActorAsync(
        PegasusDbContext context,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(actor);
        var scopes = await FindForActorAsync(context, actor, cancellationToken);
        context.RemoveRange(scopes);
    }

    /// <summary>Clears every scope held by one holder kind, inside the caller's transaction.</summary>
    internal static async Task<int> ClearForHolderKindAsync(
        PegasusDbContext context,
        ActorKind holderKind,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var kind = holderKind.ToString();
        var scopes = await context.Set<EditScopeEntity>()
            .Where(item => item.HolderKind == kind)
            .ToListAsync(cancellationToken);
        context.RemoveRange(scopes);
        return scopes.Count;
    }

    /// <summary>
    /// The scope a write is made under, proven inside the write's transaction: a version newer
    /// than the record's is refused, and the presented token must be the holder's, live or
    /// lapsed with nobody having claimed the record since. The version the scope was claimed at
    /// refuses nothing: system work moves the record's version and leaves the scope standing, as
    /// it does a Case lease, and the caller has already refused any version but the record's own.
    /// The write renews a member of staff's scope as a heartbeat does, so the edit carries on past it.
    /// A lapsed scope whose record a link is about to close is not renewed: the write is made, and the
    /// edit stays ended.
    /// </summary>
    internal static async Task RequireAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        long currentVersion,
        long expectedVersion,
        ActionActor actor,
        string? leaseToken,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(actor);
        EditScopeAuthority.RequireVersion(scopeKind, recordId, currentVersion, expectedVersion);
        var scope = await FindForUpdateAsync(context, scopeKind, recordId, cancellationToken);
        Require(scope, scopeKind, recordId, actor, leaseToken, now);
        scope!.ProvenThroughAssistant = actor.ThroughAssistant;
        if (actor.Kind == ActorKind.Staff
            && (EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now)
                || !await AwaitsClosureByLinkAsync(context, scopeKind, recordId, now, cancellationToken)))
        {
            scope.ExpiresAtUtc = now.Add(EditScopeAuthority.Duration);
        }
    }

    /// <summary>
    /// A change to a received record that leaves its version alone, proven inside the change's
    /// transaction: a member of staff's page presents the scope it holds, as for a write that
    /// moves the version. The connector's one-off change may present none and is refused while
    /// somebody else holds the record.
    /// </summary>
    internal static async Task RequireUnversionedAsync(
        PegasusDbContext context,
        IntakeRecord record,
        ActionActor actor,
        string? leaseToken,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (scopeKind, recordId) = record.ImageIntakeId is { } imageIntakeId
            ? (EditScopeKind.ImageIntake, imageIntakeId)
            : (EditScopeKind.Unidentified, record.UnidentifiedItemId!.Value);
        if (!string.IsNullOrWhiteSpace(leaseToken) || (actor.Kind == ActorKind.Staff && !actor.ThroughAssistant))
        {
            await RequireAsync(
                context, scopeKind, recordId, currentVersion: 0, expectedVersion: 0, actor, leaseToken, now, cancellationToken);
            return;
        }

        var scope = await FindForUpdateAsync(context, scopeKind, recordId, cancellationToken);
        if (scope is not null
            && EditScopeAuthority.IsHeld(scope.ExpiresAtUtc, now)
            && !EditScopeAuthority.IsHolder(ParseHolderKind(scope.HolderKind), scope.Holder, actor))
        {
            throw new EditScopeConflictException(scopeKind, recordId);
        }
    }

    /// <summary>
    /// The scope a write was made under, once the write is made at <paramref name="recordVersion"/>.
    /// It stands at the new version with its token and any request to edit, as a Case's edit
    /// carries on past its save, until it is released or lapses. A record store refuses a write
    /// that read an older version, so a second window of the same holder never overwrites one.
    /// A write that closes the record (<paramref name="closesRecord"/>) ends a member of staff's
    /// scope, as closing a Case ends its lease; one the holder's connector, Pegasus Desktop or the
    /// Automation actor wrote under stands until it is released (operator, 8 October 2026).
    /// </summary>
    internal static void Complete(
        PegasusDbContext context, EditScopeKind scopeKind, Guid recordId, long recordVersion, bool closesRecord = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        var scope = context.Set<EditScopeEntity>().Local.SingleOrDefault(item =>
            item.ScopeKind == ToCode(scopeKind) && item.RecordId == recordId);
        if (scope is null)
        {
            throw new InvalidOperationException("The edit scope was not loaded by its mutation transaction.");
        }

        if (CaseEditAuthority.WriteEndsLease(
                ParseHolderKind(scope.HolderKind), keepsLease: !closesRecord, scope.ProvenThroughAssistant))
        {
            context.Remove(scope);
            return;
        }

        scope.ExpectedVersion = recordVersion;
    }

    private static async Task<EditScopeEntity?> FindAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        CancellationToken cancellationToken) =>
        await context.Set<EditScopeEntity>().SingleOrDefaultAsync(item =>
            item.ScopeKind == ToCode(scopeKind) && item.RecordId == recordId,
            cancellationToken);

    /// <summary>
    /// The scope read <c>UPDLOCK, HOLDLOCK</c> for the rest of the transaction.
    /// A scope row has no concurrency token, so a claim, a heartbeat, a
    /// release and a write made under the scope each read it this way and
    /// queue on it; an absent scope locks its key.
    /// </summary>
    internal static async Task<EditScopeEntity?> FindForUpdateAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        CancellationToken cancellationToken,
        bool renewing = false)
    {
        var scopes = context.Set<EditScopeEntity>()
            .FromSqlInterpolated($"""
                SELECT * FROM [EditScopes] WITH (UPDLOCK, HOLDLOCK)
                WHERE [ScopeKind] = {ToCode(scopeKind)} AND [RecordId] = {recordId}
                """);
        if (renewing && scopeKind == EditScopeKind.ImageIntake)
        {
            // A system merge can finish during a staff edit. A scope kept
            // across an outcome can still be released, but cannot be renewed.
            var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
            scopes = scopes.Where(scope => context.ImageIntakes.Any(image =>
                image.Id == scope.RecordId && image.LifecycleState == awaiting));
        }
        else if (renewing && scopeKind == EditScopeKind.Unidentified)
        {
            // System work can give the item its destination during a staff edit.
            var open = nameof(UnidentifiedState.Open);
            scopes = scopes.Where(scope => context.UnidentifiedItems.Any(item =>
                item.Id == scope.RecordId && item.State == open));
        }
        else if (renewing && scopeKind == EditScopeKind.Triage)
        {
            // A Completed Triage still takes the correction of its finding; a Cancelled one no change.
            var cancelled = EfTriageStore.ToCode(TriageState.Cancelled);
            scopes = scopes.Where(scope => context.Triage.Any(triage =>
                triage.CaseId == scope.RecordId && triage.State != cancelled));
        }

        return await scopes.SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<long?> GetCurrentVersionAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        CancellationToken cancellationToken,
        bool requireEditable = false)
    {
        if (scopeKind == EditScopeKind.Triage)
        {
            return await context.Triage.AsNoTracking()
                .Where(item => item.CaseId == recordId).Select(item => (long?)item.Version)
                .SingleOrDefaultAsync(cancellationToken);
        }
        if (scopeKind == EditScopeKind.Unidentified)
        {
            // A resolved item is claimed too: Reopen runs under a scope of its own.
            return await context.UnidentifiedItems.AsNoTracking()
                .Where(item => item.Id == recordId).Select(item => (long?)item.Version)
                .SingleOrDefaultAsync(cancellationToken);
        }
        if (scopeKind != EditScopeKind.ImageIntake)
        {
            throw new ArgumentOutOfRangeException(nameof(scopeKind));
        }

        var image = await context.ImageIntakes.AsNoTracking()
            .Where(item => item.Id == recordId).Select(item => new { item.LifecycleVersion, item.LifecycleState })
            .SingleOrDefaultAsync(cancellationToken);
        if (requireEditable && image is not null)
        {
            ImageIntakeLifecycleRules.RequireTransitionable(EfImageIntakeStore.ParseState(image.LifecycleState));
        }
        return image?.LifecycleVersion;
    }

    /// <summary>
    /// Applies <see cref="EditScopeAuthority.RequireScope"/> to the retained scope, supplying the
    /// fixed-time comparison of the presented token against the retained hash.
    /// </summary>
    private static void Require(
        EditScopeEntity? scope,
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        string? leaseToken,
        DateTimeOffset now) =>
        EditScopeAuthority.RequireScope(
            scopeKind,
            recordId,
            actor,
            leaseToken,
            ParseHolderKind(scope?.HolderKind),
            scope?.Holder,
            scope?.ExpiresAtUtc,
            presented => TokenMatches(scope!.TokenHash, presented),
            now);

    private static EditScopeLease Lease(EditScopeEntity scope, EditScopeKind scopeKind, string token) =>
        new(scopeKind, scope.RecordId, token, scope.Holder, scope.ExpectedVersion, scope.ExpiresAtUtc)
        {
            Generation = scope.Generation
        };

    /// <summary>
    /// The retained plaintext token, only when it is the one the retained hash proves; anything
    /// else is unreadable and is never handed back.
    /// </summary>
    private static string? RetainedToken(EditScopeEntity scope) =>
        scope.Token is { Length: CaseEditAuthority.LeaseTokenLength } token
        && TokenMatches(scope.TokenHash, token)
            ? token
            : null;

    private static bool TokenMatches(string retainedHash, string presented) =>
        retainedHash.Length == 64
        && CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(retainedHash),
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    /// <summary>
    /// The details a replayed claim must repeat: the record, the expected version, the actor, the
    /// operation key and whether it asked to take over.
    /// </summary>
    private static string ClaimRequestHash(ClaimEditScopeRequest request) =>
        Hash(request.ResumeOwn
            // A begin that asks to resume its own scope is a different command from an ordinary
            // claim with the same key; an ordinary claim's hash is unchanged.
            ? JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                ScopeKind = ToCode(request.ScopeKind),
                request.RecordId,
                request.ExpectedVersion,
                ActorKind = request.Actor.Kind.ToString(),
                ActorSubjectId = request.Actor.SubjectId,
                OperationKey = request.OperationKey.Trim(),
                request.TakeOver,
                request.ResumeOwn
            })
            : JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                ScopeKind = ToCode(request.ScopeKind),
                request.RecordId,
                request.ExpectedVersion,
                ActorKind = request.Actor.Kind.ToString(),
                ActorSubjectId = request.Actor.SubjectId,
                OperationKey = request.OperationKey.Trim(),
                request.TakeOver
            }));

    private static ActorKind? ParseHolderKind(string? holderKind) =>
        Enum.TryParse<ActorKind>(holderKind, out var parsed) ? parsed : null;

    private static Task<List<EditScopeEntity>> FindForActorAsync(
        PegasusDbContext context,
        ActionActor actor,
        CancellationToken cancellationToken) => context.Set<EditScopeEntity>()
            .Where(item => item.HolderKind == actor.Kind.ToString()
                && item.Holder == actor.SubjectId)
            .ToListAsync(cancellationToken);

    private static void ValidateClaim(ClaimEditScopeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.ScopeKind, request.RecordId, request.Actor);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ExpectedVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
    }

    private static void ValidateHeartbeat(HeartbeatEditScopeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.ScopeKind, request.RecordId, request.Actor);
    }

    private static void ValidateRelease(ReleaseEditScopeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateScope(request.ScopeKind, request.RecordId, request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
    }

    private static void ValidateScope(EditScopeKind scopeKind, Guid recordId, ActionActor actor)
    {
        if (!Enum.IsDefined(scopeKind) || recordId == Guid.Empty)
        {
            throw new ArgumentException("A supported edit scope and record identity are required.");
        }

        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(actor.SubjectId))
        {
            throw new StaffAuthorizationException(StaffAccessRight.PerformCasework);
        }
        EditScopeAuthority.RequireActor(scopeKind, actor);
    }

    private static string ToCode(EditScopeKind scopeKind) => scopeKind.ToString();

    /// <summary>
    /// The history row a change of holder leaves on the record, by takeover or hand-over, at the
    /// record's unchanged version. Returns that version.
    /// </summary>
    private static async Task<long> AddHolderHistoryAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        ActionActor actor,
        string reason,
        string operationKey,
        string fingerprint,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (scopeKind == EditScopeKind.Triage)
        {
            var triage = await context.Triage.SingleAsync(item => item.CaseId == recordId, cancellationToken);
            EfTriageStore.AppendHistoryAt(
                context, triage, CaseEditAuthority.LeaseTakenOverEventType, actor, operationKey, reason,
                fingerprint, now, beforeVersion: triage.Version);
            return triage.Version;
        }

        var rolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role));
        if (scopeKind == EditScopeKind.Unidentified)
        {
            var item = await context.UnidentifiedItems.SingleAsync(row => row.Id == recordId, cancellationToken);
            context.UnidentifiedHistory.Add(new UnidentifiedHistoryEntity
            {
                Id = Guid.NewGuid(),
                UnidentifiedItemId = item.Id,
                PreviousState = item.State,
                NewState = item.State,
                ActorKind = actor.Kind.ToString(),
                ActorSubjectId = actor.SubjectId,
                ActorRolesJson = rolesJson,
                OccurredAtUtc = now,
                Reason = reason,
                OperationKey = operationKey
            });
            return item.Version;
        }

        var image = await context.ImageIntakes.SingleAsync(item => item.Id == recordId, cancellationToken);
        ImageIntakeLifecycleRules.RequireTransitionable(EfImageIntakeStore.ParseState(image.LifecycleState));
        context.ImageIntakeLifecycleEvents.Add(new ImageIntakeLifecycleEventEntity
        {
            Id = Guid.NewGuid(),
            ImageIntakeId = image.Id,
            EventType = CaseEditAuthority.LeaseTakenOverEventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = rolesJson,
            Reason = reason,
            OperationKey = operationKey,
            RequestFingerprint = fingerprint,
            OccurredAtUtc = now,
            BeforeVersion = image.LifecycleVersion,
            AfterVersion = image.LifecycleVersion
        });
        return image.LifecycleVersion;
    }

    /// <summary>Refuses a request whose key a record's history already holds: its hand-over is written under it.</summary>
    private static async Task RequireUnusedHistoryKeyAsync(
        PegasusDbContext context,
        EditScopeKind scopeKind,
        Guid recordId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        switch (scopeKind)
        {
            case EditScopeKind.Triage:
                if (await context.TriageHistory.AsNoTracking().AnyAsync(
                        item => item.OperationKey == operationKey, cancellationToken))
                {
                    throw new TriageOperationConflictException(recordId, operationKey);
                }
                break;
            case EditScopeKind.Unidentified:
                if (await context.UnidentifiedHistory.AsNoTracking().AnyAsync(
                        item => item.OperationKey == operationKey, cancellationToken))
                {
                    throw new UnidentifiedOperationConflictException();
                }
                break;
            default:
                if (await context.ImageIntakeLifecycleEvents.AsNoTracking().AnyAsync(
                        item => item.OperationKey == operationKey, cancellationToken))
                {
                    var originReceiptId = await context.ImageIntakes.AsNoTracking()
                        .Where(item => item.Id == recordId)
                        .Select(item => item.OriginReceiptId)
                        .SingleAsync(cancellationToken);
                    throw new ImageIntakeOperationConflictException(originReceiptId, operationKey);
                }
                break;
        }
    }

    /// <summary>
    /// The takeover history line for a Case lease or an edit scope, naming the previous holder by
    /// <see cref="CaseEditAuthorityHolder.ResolveAsync"/> with the account read inside the
    /// caller's transaction.
    /// </summary>
    internal static async Task<string> TakeOverHistoryReasonAsync(
        PegasusDbContext context,
        ActorKind? previousHolderKind,
        string previousHolder,
        CancellationToken cancellationToken) =>
        (await ResolveHolderAsync(context, previousHolderKind, previousHolder, cancellationToken))
            .TakeOverHistoryReason;

    /// <summary>
    /// The one way a retained holder or requester is named for history: the Automation Actor by
    /// its kind, a member of staff by account name, otherwise unnamed.
    /// </summary>
    internal static Task<CaseEditAuthorityHolder> ResolveHolderAsync(
        PegasusDbContext context,
        ActorKind? holderKind,
        string holder,
        CancellationToken cancellationToken) =>
        CaseEditAuthorityHolder.ResolveAsync(
            holderKind,
            holder,
            (staffId, token) => context.Users.AsNoTracking()
                .Where(item => item.Id == staffId)
                .Select(item => item.UserName)
                .SingleOrDefaultAsync(token),
            cancellationToken);

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
