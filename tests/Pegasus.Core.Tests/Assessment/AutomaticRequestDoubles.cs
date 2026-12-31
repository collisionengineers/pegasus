using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Tests.Workflow;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Assessment;

/// <summary>
/// The doubles the automatic request tests share: the valuation tests and the
/// Experian check tests run the one <see cref="RunAutomaticRequest"/>.
/// </summary>
internal static class AutomaticRequestDoubles
{
    /// <summary>
    /// The runner over the given doubles. With no history check given, Experian
    /// is not connected; with no leases given, no lease is ever claimed.
    /// </summary>
    public static RunAutomaticRequest Runner(
        IFetchGuideValuation fetch,
        ICaseDataQueries caseData,
        RecordingAutomaticStore store,
        DateTimeOffset now,
        bool enabled = true,
        RunVehicleHistoryCheck? historyCheck = null,
        ScriptedCaseLeases? leases = null,
        TimeProvider? clock = null,
        IGuideValuationFetchLedger? ledger = null,
        IAutomaticRequestLog? log = null) =>
        new(
            fetch,
            ledger ?? new EmptyGuideValuationFetchLedger(),
            historyCheck ?? new RunVehicleHistoryCheck(
                [], caseData, new SaveAssessment(new UnusedAssessmentStore()), new KeptHistoryAnswers()),
            new OneCommandEditAuthority(
                new CaseEditLeases(leases ?? new ScriptedCaseLeases(), new RecordingCaseEditSignal()),
                new UnusedEditScopes(),
                new UnusedEditScopes()),
            caseData,
            store,
            new FixedAutomaticSwitch(enabled),
            clock ?? new FixedAutomaticClock(now),
            log);

    public static AutomaticRequestTarget Open() =>
        new(IsOpen: true, HoldsAnswer: false, EditLeaseExpiresAtUtc: null, AcceptsAssessment: true);
}

internal sealed class RecordingAutomaticStore(AutomaticRequestTarget target, bool begins = true)
    : IAutomaticRequestStore
{
    /// <summary>The target the next read answers: once asked again, it names the work asked for, as the row does.</summary>
    private AutomaticRequestTarget current = target;
    private bool pending = true;
    private bool processing;
    private Guid? begunWork;
    private string? activeLeaseToken;
    private DateTimeOffset? leaseExpiresAtUtc;
    private AutomaticRequestKind? begunKind;

    public List<string> Steps { get; } = [];

    public List<(ActionActor Actor, ValuationDetails Card)> Recorded { get; } = [];

    public List<AutomaticRequestKind> TargetsRead { get; } = [];

    /// <summary>The typed reason each settlement was given, in order; null for one with none.</summary>
    public List<GuideValuationNotValuedReason?> NotValuedReasons { get; } = [];

    /// <summary>Injected failure before the completion CAS acknowledges a terminal write.</summary>
    public Exception? CompleteFailure { get; set; }

    public Task<IReadOnlyList<AutomaticRequest>> ListDueAutomaticAsync(
        DateTimeOffset nowUtc, int maximumItems, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<AutomaticRequestTarget?> ReadAutomaticTargetAsync(
        Guid caseId, AutomaticRequestKind kind, CancellationToken cancellationToken)
    {
        TargetsRead.Add(kind);
        return Task.FromResult<AutomaticRequestTarget?>(current);
    }

    public Task<bool> DeferAutomaticAsync(
        AutomaticRequest request, DateTimeOffset dueAtUtc, bool isReadingWait, CancellationToken cancellationToken)
    {
        Steps.Add(isReadingWait ? $"defer-reading:{dueAtUtc:O}" : $"defer:{dueAtUtc:O}");
        return Task.FromResult(pending);
    }

    /// <summary>The work the request begins on; the Case's current work is not the primary one by default.</summary>
    public Guid BegunWork { get; set; } = new("c0c0c0c0-0000-0000-0000-000000000001");

    /// <summary>The work each card was recorded on.</summary>
    public List<Guid> RecordedOn { get; } = [];

    /// <summary>A request asked again begins on the work its first ask began on, as the row keeps it.</summary>
    public Task<AutomaticRequestClaim?> BeginAutomaticAsync(AutomaticRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        Steps.Add("begin");
        if (!begins || !pending)
        {
            return Task.FromResult<AutomaticRequestClaim?>(null);
        }

        pending = false;
        processing = true;
        begunWork = current.AskedBeforeOn ?? BegunWork;
        begunKind = request.Kind;
        activeLeaseToken = Guid.NewGuid().ToString("N");
        leaseExpiresAtUtc = nowUtc + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var claim = new AutomaticRequestClaim(
            request.WorkItemId, begunWork.Value, current.AskedBeforeOn is not null,
            request.FailureCode, nowUtc, request.AttemptCount + 1, activeLeaseToken);
        return Task.FromResult<AutomaticRequestClaim?>(claim);
    }

    /// <summary>The work the last begin answered, which the ask again keeps.</summary>
    public Task<bool> AskAgainAutomaticAsync(
        AutomaticRequestClaim claim, DateTimeOffset dueAtUtc, CancellationToken cancellationToken)
    {
        Steps.Add($"ask-again:{dueAtUtc:O}");
        if (!processing || begunWork != claim.WorkId || claim.AskedBefore || activeLeaseToken != claim.LeaseToken)
        {
            return Task.FromResult(false);
        }

        current = current with { AskedBeforeOn = current.AskedBeforeOn ?? claim.WorkId };
        processing = false;
        pending = true;
        begunWork = null;
        activeLeaseToken = null;
        leaseExpiresAtUtc = null;
        return Task.FromResult(true);
    }

    public Task<int> RecoverStaleProcessingAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleBeforeUtc,
        DateTimeOffset askAgainDueAtUtc,
        CancellationToken cancellationToken)
    {
        if (!processing || leaseExpiresAtUtc is null || leaseExpiresAtUtc > nowUtc)
        {
            return Task.FromResult(0);
        }

        var isValuation = begunKind is { } kind && AutomaticRequestPolicy.Source(kind) is not null;
        if (!isValuation || current.AskedBeforeOn is not null)
        {
            Steps.Add("recover:complete:Unavailable");
            processing = false;
            pending = false;
            activeLeaseToken = null;
            leaseExpiresAtUtc = null;
            return Task.FromResult(1);
        }

        Steps.Add($"recover:ask-again:{askAgainDueAtUtc:O}");
        current = current with { AskedBeforeOn = begunWork };
        processing = false;
        pending = true;
        begunWork = null;
        activeLeaseToken = null;
        leaseExpiresAtUtc = null;
        return Task.FromResult(1);
    }

    public Task<AutomaticRequestSettlement?> ReadSettledAutomaticAsync(
        Guid caseId, AutomaticRequestKind kind, CaseWorkSelector work, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> CompleteAutomaticAsync(
        AutomaticRequest request,
        AutomaticRequestPhase expectedPhase,
        AutomaticRequestClaim? claim,
        AutomaticRequestOutcome outcome,
        GuideValuationNotValuedReason? notValuedReason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        Steps.Add($"complete:{outcome}");
        NotValuedReasons.Add(notValuedReason);
        if (CompleteFailure is { } failure)
        {
            return Task.FromException<bool>(failure);
        }

        var phaseMatches = expectedPhase == AutomaticRequestPhase.Pending
            ? pending && claim is null
            : expectedPhase == AutomaticRequestPhase.Processing
                && processing
                && claim?.WorkId == begunWork
                && claim?.AskedBefore == (current.AskedBeforeOn is not null)
                && claim?.LeaseToken == activeLeaseToken;
        if (!phaseMatches)
        {
            return Task.FromResult(false);
        }

        pending = false;
        processing = false;
        activeLeaseToken = null;
        leaseExpiresAtUtc = null;
        return Task.FromResult(true);
    }

    public Task<bool> RecordAutomaticAsync(
        Guid caseId,
        Guid workId,
        ActionActor actor,
        string operationKey,
        ValuationDetails card,
        DateTimeOffset nowUtc,
        AutomaticRequestClaim? claim,
        CancellationToken cancellationToken)
    {
        if (claim is not null
            && (!processing || begunWork != workId || activeLeaseToken != claim.LeaseToken))
        {
            return Task.FromResult(false);
        }

        Steps.Add("record");
        Recorded.Add((actor, card));
        RecordedOn.Add(workId);
        return Task.FromResult(true);
    }
}

internal sealed class FixedAutomaticSwitch(bool on) : IAutomaticRequestControl
{
    public Task<bool> IsEnabledAsync(AutomaticRequestKind kind, CancellationToken cancellationToken) =>
        Task.FromResult(on);

    public Task<IReadOnlyDictionary<AutomaticRequestKind, bool>> ReadAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<bool> SetEnabledAsync(
        AutomaticRequestKind kind,
        bool enabled,
        ActionActor actor,
        string? reason,
        string operationKey,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>
/// The Case lease port as the automatic check meets it: each claim is
/// recorded and answered with a lease, or refused with <see cref="ClaimRefusal"/>;
/// each release is recorded.
/// </summary>
internal sealed class ScriptedCaseLeases : ILeaseCaseForEdit
{
    public const string Token = "automatic-lease-token";

    public Exception? ClaimRefusal { get; init; }

    public List<ClaimCaseEditLeaseRequest> Claims { get; } = [];

    public List<ReleaseCaseEditLeaseRequest> Releases { get; } = [];

    public Task<CaseEditLease> ClaimAsync(ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken)
    {
        Claims.Add(request);
        return ClaimRefusal is { } refusal
            ? Task.FromException<CaseEditLease>(refusal)
            : Task.FromResult(new CaseEditLease(
                request.CaseId,
                Token,
                request.Actor.SubjectId,
                request.ExpectedVersion,
                DateTimeOffset.UnixEpoch.AddYears(100)));
    }

    public Task ReleaseAsync(ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken)
    {
        Releases.Add(request);
        return Task.CompletedTask;
    }

    public Task<CaseEditLease> HeartbeatAsync(HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CaseEditLease?> ResumeAsync(ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal sealed class UnusedEditScopes : IEditScopeLeases, IEditScopeRequests
{
    public Task<EditScopeRequestRaised> RaiseRequestAsync(
        RaiseEditScopeRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task AnswerRequestAsync(AnswerEditScopeRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EditScopeRequestView> ReadRequestAsync(
        EditScopeKind scopeKind, Guid recordId, ActionActor actor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EditScopeSnapshot?> GetActiveAsync(
        EditScopeKind scopeKind, Guid recordId, ActionActor actor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EditScopeLease> ClaimAsync(ClaimEditScopeRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EditScopeLease> HeartbeatAsync(HeartbeatEditScopeRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task RequireMaterialFreeAsync(IReadOnlyCollection<Guid> receiptIds, ActionActor actor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task ReleaseAsync(ReleaseEditScopeRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

internal sealed class UnusedAssessmentStore : ICaseAssessmentStore
{
    public Task<CaseAssessmentProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CaseAssessmentProjection> SaveAsync(SaveAssessmentRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>No valuation source is connected; nothing is fetched.</summary>
internal sealed class NoGuideValuations : IFetchGuideValuation
{
    public Task<GuideValuationQuote> ExecuteAsync(FetchGuideValuationRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public bool IsConnected(ValuationSource source) => false;
}

internal sealed class EmptyGuideValuationFetchLedger : IGuideValuationFetchLedger
{
    public Task<string?> TryClaimAsync(
        GuideValuationFetchKey key,
        ActionActor actor,
        DateTimeOffset nowUtc,
        DateTimeOffset claimExpiresAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<Guid?> MarkAnsweredAsync(
        GuideValuationFetchKey key,
        string claimToken,
        ActionActor actor,
        decimal retailValue,
        decimal tradeValue,
        DateOnly quotedMonth,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task ReleaseAsync(GuideValuationFetchKey key, string claimToken, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<GuideValuationAnswer>>([]);

    public Task<GuideValuationAnswer?> FindLatestAnswerByActorAsync(
        Guid caseId, ValuationSource source, ActionActor actor, CancellationToken cancellationToken) =>
        Task.FromResult<GuideValuationAnswer?>(null);

    public Task<GuideValuationAnswer?> FindUnheldAnswerAsync(
        GuideValuationFetchKey key, CaseWorkSelector work, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        Task.FromResult<GuideValuationAnswer?>(null);
}

internal sealed class FixedAutomaticClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset current = now;

    public override DateTimeOffset GetUtcNow() => current;

    public void Advance(TimeSpan delta) => current += delta;
}

/// <summary>The kept history answers, one for a Case and registration, in memory.</summary>
internal sealed class KeptHistoryAnswers : IVehicleHistoryCheckAnswers
{
    private readonly Dictionary<(Guid, string), VehicleHistoryCheckResult> kept = [];

    public Task<IAsyncDisposable> HoldAsync(
        Guid caseId, string registration, CancellationToken cancellationToken) =>
        Task.FromResult<IAsyncDisposable>(new MemoryStream());

    public Task<bool> IsRecordedAsync(SaveAssessmentRequest check, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    public Task<VehicleHistoryCheckResult?> FindAsync(
        Guid caseId, string registration, long observedVersion, CancellationToken cancellationToken) =>
        Task.FromResult(kept.GetValueOrDefault((caseId, registration)));

    public Task KeepAsync(
        Guid caseId, string registration, VehicleHistoryCheckResult answer, CancellationToken cancellationToken)
    {
        kept[(caseId, registration)] = answer;
        return Task.CompletedTask;
    }
}
