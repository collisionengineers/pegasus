using System.Runtime.ExceptionServices;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Assessment;

/// <summary>
/// The acts a new Case asks automatically, each behind its own Administrator
/// switch: the Glass's,
/// Brego, Cazana and CAP valuations and the Experian vehicle history check.
/// </summary>
public enum AutomaticRequestKind
{
    GlassesValuation,
    BregoValuation,
    CazanaValuation,
    CapValuation,
    VehicleHistoryCheck,
}

/// <summary>
/// The Administrator's switches for the automatic requests, held beside the
/// Send to AI switch and in the same shape
/// (<see cref="Pegasus.Core.AiWork.ISendToAiControl"/>). Case creation reads
/// them: a Case created while a switch is off has no
/// request of that kind, then or later.
/// </summary>
public interface IAutomaticRequestControl
{
    Task<bool> IsEnabledAsync(AutomaticRequestKind kind, CancellationToken cancellationToken);

    /// <summary>Every kind's switch, read at once.</summary>
    Task<IReadOnlyDictionary<AutomaticRequestKind, bool>> ReadAsync(CancellationToken cancellationToken);

    Task<bool> SetEnabledAsync(
        AutomaticRequestKind kind,
        bool enabled,
        ActionActor actor,
        string? reason,
        string operationKey,
        CancellationToken cancellationToken);
}

/// <summary>
/// One due-listed automatic request and the row snapshot used to condition
/// claim, deferral and pending settlement updates.
/// </summary>
public sealed record AutomaticRequest(
    Guid WorkItemId,
    Guid CaseId,
    AutomaticRequestKind Kind,
    DateTimeOffset DueAtUtc = default,
    int AttemptCount = 0,
    string? FailureCode = null);

/// <summary>The work item and retry status atomically admitted by Begin.</summary>
public sealed record AutomaticRequestClaim(
    Guid WorkItemId,
    Guid WorkId,
    bool AskedBefore,
    string? FailureCode = null,
    DateTimeOffset DueAtUtc = default,
    int AttemptCount = 0,
    string? LeaseToken = null);

/// <summary>
/// What the Case is as its automatic request finds it: whether it is open,
/// whether its current work already holds the answer (a card of the
/// valuation's source, or Vehicle history text for the history check), its
/// edit lease, and whether its lifecycle state accepts an assessment save
/// (<see cref="AssessmentPolicy.IsWritableState"/>), so its Vehicle history
/// text is editable. For a valuation it also says whether a file that arrived
/// with the Case (a current, confirmed version of a file of the receipt that
/// created it) has no reading outcome yet (<paramref name="DocumentsUnread"/>),
/// and how many times the request has waited for one
/// (<paramref name="ReadingWaits"/>). <paramref name="AskedBeforeOn"/> is the
/// work the provider was asked for once already and could not answer, so this
/// is the one ask again (<see cref="AutomaticRequestPolicy.AsksAgain"/>); the
/// ask again is for that work, whichever is current, so the answer and the
/// readiness are read on it. Null on a first ask.
/// </summary>
public sealed record AutomaticRequestTarget(
    bool IsOpen,
    bool HoldsAnswer,
    DateTimeOffset? EditLeaseExpiresAtUtc,
    bool AcceptsAssessment,
    bool DocumentsUnread = false,
    int ReadingWaits = 0,
    Guid? AskedBeforeOn = null)
{
    /// <summary>Whether the provider was asked once already and could not answer.</summary>
    public bool AskedBefore => AskedBeforeOn is not null;
}

/// <summary>
/// How a Case's automatic request of one kind settled: its outcome and, for
/// a valuation the provider answered it cannot value, the provider's typed
/// reason (null for any other outcome, and for a request settled before the
/// reason was kept).
/// </summary>
public sealed record AutomaticRequestSettlement(
    AutomaticRequestOutcome Outcome,
    GuideValuationNotValuedReason? NotValuedReason);

/// <summary>
/// The automatic requests and the Case they ask for. A request is recorded
/// once, by Case creation, so a Case has one automatic request of each kind
/// ever; this store reads, waits, starts and settles it, and
/// records a valuation's card as system work: the Case version advances and
/// the edit lease is left as it is.
/// </summary>
public interface IAutomaticRequestStore
{
    /// <summary>The waiting requests of every kind due by <paramref name="nowUtc"/>, oldest first.</summary>
    Task<IReadOnlyList<AutomaticRequest>> ListDueAutomaticAsync(
        DateTimeOffset nowUtc,
        int maximumItems,
        CancellationToken cancellationToken);

    /// <summary>
    /// The Case and whether its current work already holds the kind's answer;
    /// null when no Case has a workflow.
    /// </summary>
    Task<AutomaticRequestTarget?> ReadAutomaticTargetAsync(
        Guid caseId,
        AutomaticRequestKind kind,
        CancellationToken cancellationToken);

    /// <summary>
    /// Leaves the request waiting until <paramref name="dueAtUtc"/>. A wait
    /// for the Case's files to be read (<paramref name="isReadingWait"/>) is
    /// counted on the request, so the wait is bounded
    /// (<see cref="AutomaticRequestPolicy.ReadingWaitLimit"/>).
    /// </summary>
    Task<bool> DeferAutomaticAsync(
        AutomaticRequest request,
        DateTimeOffset dueAtUtc,
        bool isReadingWait,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks the request as asked, before the provider is asked, so a host
    /// that stops meanwhile never asks it again, and answers the work it is
    /// asked for: the Case's
    /// current work as it begins, which the ask, its figures and its card then
    /// keep, whichever work is current after. A request asked again is for
    /// the work its first ask was for. Null when it no longer waits.
    /// </summary>
    Task<AutomaticRequestClaim?> BeginAutomaticAsync(AutomaticRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Leaves a request the provider could not answer waiting until
    /// <paramref name="dueAtUtc"/> for its one ask again, marked so that the
    /// target read says so, with the work it was asked for
    /// (<see cref="AutomaticRequestTarget.AskedBeforeOn"/>), which the ask
    /// again keeps; nothing is settled. It succeeds only while the item is
    /// Processing for the work pinned in <paramref name="claim"/>. The ask
    /// again is not a wait for the Case's files and spends none of
    /// <see cref="AutomaticRequestPolicy.ReadingWaitLimit"/>.
    /// </summary>
    Task<bool> AskAgainAutomaticAsync(
        AutomaticRequestClaim claim,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// How the Case's automatic request of the kind settled, when it was made
    /// for the work <paramref name="work"/> selects; null while it still waits
    /// or is being asked, when it was made for another work, or when the Case
    /// has none.
    /// </summary>
    Task<AutomaticRequestSettlement?> ReadSettledAutomaticAsync(
        Guid caseId,
        AutomaticRequestKind kind,
        CaseWorkSelector work,
        CancellationToken cancellationToken);

    /// <summary>
    /// Settles the request with its outcome only from the expected phase. A
    /// pending-only outcome must still match the listed request; a processing
    /// outcome must carry the claim this pass atomically began.
    /// A successfully settled request is never asked again. A
    /// valuation the provider answered it cannot value
    /// (<see cref="AutomaticRequestOutcome.NotValued"/>) also stores the
    /// provider's typed <paramref name="notValuedReason"/>, with the work the
    /// request was made for, so the outcome of each guide on each work can be
    /// read and told apart; any other outcome stores none.
    /// </summary>
    Task<bool> CompleteAutomaticAsync(
        AutomaticRequest request,
        AutomaticRequestPhase expectedPhase,
        AutomaticRequestClaim? claim,
        AutomaticRequestOutcome outcome,
        GuideValuationNotValuedReason? notValuedReason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Recovers automatic requests stranded in <c>processing</c> after a host
    /// crash, restart or unhandled failure whose processing lease has expired:
    /// a leased automatic valuation on its first ask is moved back to
    /// <c>pending</c> due at <paramref name="askAgainDueAtUtc"/> marked as
    /// asked before; a valuation already asked before, any history check
    /// (asked once only), and any legacy row with no lease past
    /// <paramref name="staleBeforeUtc"/> is settled directly as
    /// <see cref="AutomaticRequestOutcome.Unavailable"/> without asking again.
    /// Returns the number of rows recovered.
    /// </summary>
    Task<int> RecoverStaleProcessingAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleBeforeUtc,
        DateTimeOffset askAgainDueAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a valuation's card on the work the request began on
    /// (<paramref name="workId"/>) in one transaction while the Case is open,
    /// that work holds no card of the source, and (when <paramref name="claim"/>
    /// is supplied) the work item still holds that exact <c>processing</c>
    /// lease; false, with nothing written, otherwise.
    /// </summary>
    Task<bool> RecordAutomaticAsync(
        Guid caseId,
        Guid workId,
        ActionActor actor,
        string operationKey,
        ValuationDetails card,
        DateTimeOffset nowUtc,
        AutomaticRequestClaim? claim,
        CancellationToken cancellationToken);
}

/// <summary>
/// The phase an automatic request must still be in when completion is
/// attempted; replaces the former implicit Pending-or-Processing update.
/// </summary>
public enum AutomaticRequestPhase
{
    Pending,
    Processing,
}

/// <summary>What became of one automatic request on one pass.</summary>
public enum AutomaticRequestOutcome
{
    /// <summary>The card, or the Vehicle history text, was recorded.</summary>
    Recorded,

    /// <summary>
    /// The request waits: the Case is being edited, or its registration (and,
    /// for a valuation, its mileage) is not yet accepted. A begun valuation
    /// whose work holds no accepted accident date ends so, unasked.
    /// </summary>
    Waiting,

    /// <summary>The Administrator's switch for the kind is off, so the request is settled unasked.</summary>
    SwitchedOff,

    /// <summary>
    /// The Case is closed or archived, its current work already holds the
    /// answer (a card of the source, or Vehicle history text), or the source
    /// is being asked for this month already.
    /// </summary>
    NotNeeded,

    /// <summary>
    /// The provider answered that it cannot value the vehicle, or holds no
    /// vehicle for the registration.
    /// </summary>
    NotValued,

    /// <summary>The provider is not connected on this host or could not answer.</summary>
    Unavailable,

    /// <summary>
    /// The provider answered, but the Case closed, took the answer meanwhile
    /// or refused the write.
    /// </summary>
    NotRecorded,
}

/// <summary>
/// The automatic requests: one request per kind per Case, recorded at its
/// creation while the kind's switch is on, beside the automatic vehicle
/// lookup.
/// </summary>
public static class AutomaticRequestPolicy
{
    /// <summary>The Glass's recorder; existing rows and history carry it.</summary>
    public const string GlassesActorId = "glass-valuation";

    public const string BregoActorId = "brego-valuation";

    public const string CazanaActorId = "cazana-valuation";

    public const string CapActorId = "cap-valuation";

    /// <summary>The recorder of the automatic Experian check's Vehicle history text.</summary>
    public const string VehicleHistoryCheckActorId = "vehicle-history-check";

    private static readonly ActionActor GlassesActor = ActionActor.Automation(GlassesActorId);
    private static readonly ActionActor BregoActor = ActionActor.Automation(BregoActorId);
    private static readonly ActionActor CazanaActor = ActionActor.Automation(CazanaActorId);
    private static readonly ActionActor CapActor = ActionActor.Automation(CapActorId);
    private static readonly ActionActor VehicleHistoryCheckActor = ActionActor.Automation(VehicleHistoryCheckActorId);

    /// <summary>How long a waiting request waits before it is read again.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How many times a valuation waits, one <see cref="Wait"/> each, for the
    /// files that arrived with the Case to be read before it asks on whatever
    /// figure stands: ten minutes. A file that cannot be read never gets an
    /// outcome, so the wait is bounded rather than for ever ("10 minutes",
    /// operator, 6 December 2026).
    /// </summary>
    public const int ReadingWaitLimit = 10;

    /// <summary>
    /// How long after an ask Glass's could not answer it is asked once more
    /// ("2 minutes", operator, 8 December 2026).
    /// </summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long an automatic request may hold <c>processing</c> before recovery
    /// treats it as abandoned after a crash or restart, and how long an
    /// unexpected failure waits before asking once more: reuses
    /// <see cref="GuideValuationFetchPolicy.ClaimDuration"/> (ten minutes) so
    /// recovery never races an in-flight provider call and any live
    /// <c>Asking</c> fetch-ledger claim has lapsed before the one retry runs.
    /// </summary>
    public static readonly TimeSpan ProcessingLeaseDuration = GuideValuationFetchPolicy.ClaimDuration;

    /// <summary>
    /// Whether an automatic request that failed unexpectedly after beginning is
    /// asked once more rather than settled: any automatic valuation on its first
    /// ask ("Ask once more, then end", operator, 11 December 2026). The history
    /// check is never asked twice.
    /// </summary>
    public static bool AsksAgainAfterUnexpectedFailure(
        AutomaticRequestKind kind,
        AutomaticRequestClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return Source(kind) is not null && !claim.AskedBefore;
    }

    /// <summary>
    /// Whether an answered ask is asked once more rather than settled: the
    /// automatic Glass's valuation, when the provider could not answer and it
    /// has not been asked again before ("Retry 'unavailable' once", operator,
    /// 8 December 2026). A vehicle the provider cannot value stays settled, and
    /// the other kinds are asked once.
    /// </summary>
    public static bool AsksAgain(
        AutomaticRequestKind kind,
        AutomaticRequestOutcome outcome,
        AutomaticRequestClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return kind == AutomaticRequestKind.GlassesValuation
            && outcome == AutomaticRequestOutcome.Unavailable
            && !claim.AskedBefore;
    }

    /// <summary>
    /// Whether the Glass's card says why the automatic valuation of the work on
    /// show came back empty: the request settled as not valued, with the
    /// provider's reason, or as unavailable, and the work holds no Glass's
    /// valuation (<paramref name="holdsValuation"/>). "The card shows exactly
    /// what a press of Get valuation would have shown for that reason. The
    /// notice goes once a Glass's valuation is recorded" (operator, 8 December
    /// 2026). No other kind's card says so.
    /// </summary>
    public static bool ShowsEmptyNotice(
        AutomaticRequestKind kind,
        AutomaticRequestSettlement settlement,
        bool holdsValuation)
    {
        ArgumentNullException.ThrowIfNull(settlement);
        return kind == AutomaticRequestKind.GlassesValuation
            && !holdsValuation
            && (settlement.Outcome == AutomaticRequestOutcome.Unavailable
                || settlement is { Outcome: AutomaticRequestOutcome.NotValued, NotValuedReason: not null });
    }

    /// <summary>
    /// Whether a valuation still waits for the files that arrived with the Case
    /// to be read (D13: "Wait until the documents and pictures that arrived with
    /// the Case have been read (minutes, not days), then ask on whatever figure
    /// stands"): a file has no outcome yet and the wait has not spent
    /// <see cref="ReadingWaitLimit"/>. The history check never waits for it.
    /// </summary>
    public static bool WaitsForReading(AutomaticRequestKind kind, AutomaticRequestTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Source(kind) is not null
            && target.DocumentsUnread
            && target.ReadingWaits < ReadingWaitLimit;
    }

    /// <summary>
    /// Whether this check waits for the files and for nothing else: it is the
    /// wait the ten checks count. A check that waits for the facts or for a
    /// held edit lease is not one, so those do not spend the ten.
    /// </summary>
    public static bool IsReadingWait(
        AutomaticRequestKind kind,
        AutomaticRequestTarget target,
        bool hasVehicleFacts,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(target);
        return hasVehicleFacts
            && !CaseEditAuthority.IsHeld(target.EditLeaseExpiresAtUtc, nowUtc)
            && WaitsForReading(kind, target);
    }

    /// <summary>The valuation source the kind asks; null for the history check.</summary>
    public static ValuationSource? Source(AutomaticRequestKind kind) => kind switch
    {
        AutomaticRequestKind.GlassesValuation => ValuationSource.Glasses,
        AutomaticRequestKind.BregoValuation => ValuationSource.Brego,
        AutomaticRequestKind.CazanaValuation => ValuationSource.Cazana,
        AutomaticRequestKind.CapValuation => ValuationSource.Cap,
        AutomaticRequestKind.VehicleHistoryCheck => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The automatic request kind is unknown."),
    };

    /// <summary>The Automation recorder the kind's request is made and recorded as.</summary>
    public static ActionActor Actor(AutomaticRequestKind kind) => kind switch
    {
        AutomaticRequestKind.GlassesValuation => GlassesActor,
        AutomaticRequestKind.BregoValuation => BregoActor,
        AutomaticRequestKind.CazanaValuation => CazanaActor,
        AutomaticRequestKind.CapValuation => CapActor,
        AutomaticRequestKind.VehicleHistoryCheck => VehicleHistoryCheckActor,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The automatic request kind is unknown."),
    };

    /// <summary>A closed Case, or a work that already holds the answer, needs no automatic request.</summary>
    public static bool IsNeeded(AutomaticRequestTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.IsOpen && !target.HoldsAnswer;
    }

    /// <summary>
    /// Whether the work holds the facts the kind asks about: a valuation values
    /// an accepted registration at an accepted mileage
    /// (<see cref="FetchGuideValuation.HasVehicleFacts"/>); the history check
    /// checks the accepted registration Run Experian check checks
    /// (<see cref="RunVehicleHistoryCheck.AcceptedRegistration"/>).
    /// </summary>
    public static bool HasFacts(AutomaticRequestKind kind, CaseDataProjection data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return Source(kind) is null
            ? !string.IsNullOrWhiteSpace(RunVehicleHistoryCheck.AcceptedRegistration(data))
            : FetchGuideValuation.HasVehicleFacts(data);
    }

    /// <summary>
    /// The month an automatic valuation is asked in: the one Get valuation asks
    /// a card with no month in (<see cref="GuideValuationFetchPolicy.DefaultMonth"/>),
    /// the month of the work's accepted accident date. A work that holds no
    /// accepted accident date gets no automatic valuation, so the answer is
    /// null ("no auto value", operator, 30 December 2026). A source valued only
    /// as it stands today (CAP) does not depend on the date: it is asked in the
    /// current month whatever the work holds.
    /// </summary>
    public static DateOnly? ValuationMonth(ValuationSource source, CaseDataProjection data, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(data);
        var incident = data.Accident.IncidentDate;
        return ValuationSources.IsValuedTodayOnly(source) || (incident.Confirmed ?? incident.Fact) is not null
            ? GuideValuationFetchPolicy.DefaultMonth(source, data, today)
            : null;
    }

    /// <summary>
    /// System work yields to a held edit lease, and the request waits
    /// for the facts it asks about (<see cref="HasFacts"/>): as the vehicle
    /// lookup waits for a registration, and so a mileage the vehicle lookup
    /// fills is the one valued. The history check is Run Experian check run by
    /// the system, which is offered only while the Vehicle history text is
    /// editable, so it also waits while the Case's state accepts no
    /// assessment save, such as a Held Case; a valuation does not, but waits
    /// for the files that arrived with the Case to be read
    /// (<see cref="WaitsForReading"/>).
    /// </summary>
    public static bool Waits(
        AutomaticRequestKind kind,
        AutomaticRequestTarget target,
        bool hasVehicleFacts,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(target);
        return !hasVehicleFacts
            || CaseEditAuthority.IsHeld(target.EditLeaseExpiresAtUtc, nowUtc)
            || (Source(kind) is null && !target.AcceptsAssessment)
            || WaitsForReading(kind, target);
    }
}

/// <summary>
/// Runs a Case's automatic requests. A valuation is Get valuation run by the
/// system: the same <see cref="IFetchGuideValuation"/> for the current work and
/// the month of its accepted accident date
/// (<see cref="AutomaticRequestPolicy.ValuationMonth"/>), so the report is
/// filed and an empty VIN filled as they are for staff, and the figures are recorded as the card a Save records. The
/// history check is Run Experian check run by the system under an edit lease
/// it claims for that one command and gives back. Each provider
/// is asked at most once per request, but for Glass's could not answer, which
/// is asked once more <see cref="AutomaticRequestPolicy.AskAgainAfter"/> later;
/// whatever the last ask answers settles the request, and any later ask is
/// staff-started.
/// </summary>
/// <summary>Structured log sink for automatic request decisions taken in Core.</summary>
public interface IAutomaticRequestLog
{
    void StoredAnswerRegistrationChanged(
        Guid caseId,
        AutomaticRequestKind kind,
        string storedRegistration,
        string? currentRegistration);
}

/// <summary>
/// Runs one automatic request: settles it unasked when its switch is off, its
/// source is not connected, or the Case no longer needs it; defers while the
/// Case is edited or still waiting for its facts; otherwise asks once (twice
/// for Glass's when it could not answer, or once more on an unexpected
/// valuation failure) and settles the request on what came back.
/// </summary>
public sealed class RunAutomaticRequest(
    IFetchGuideValuation fetch,
    IGuideValuationFetchLedger ledger,
    RunVehicleHistoryCheck historyCheck,
    OneCommandEditAuthority editAuthority,
    ICaseDataQueries caseData,
    IAutomaticRequestStore store,
    IAutomaticRequestControl control,
    TimeProvider timeProvider,
    IAutomaticRequestLog? log = null)
{
    /// <summary>How many requests one pass reads.</summary>
    public const int BatchSize = 10;

    private readonly IFetchGuideValuation _fetch = fetch ?? throw new ArgumentNullException(nameof(fetch));
    private readonly IGuideValuationFetchLedger _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    private readonly RunVehicleHistoryCheck _historyCheck =
        historyCheck ?? throw new ArgumentNullException(nameof(historyCheck));
    private readonly OneCommandEditAuthority _editAuthority =
        editAuthority ?? throw new ArgumentNullException(nameof(editAuthority));
    private readonly ICaseDataQueries _caseData = caseData ?? throw new ArgumentNullException(nameof(caseData));
    private readonly IAutomaticRequestStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IAutomaticRequestControl _control =
        control ?? throw new ArgumentNullException(nameof(control));
    private readonly TimeProvider _timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    private readonly IAutomaticRequestLog? _log = log;

    public Task<int> RecoverStaleProcessingAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        return _store.RecoverStaleProcessingAsync(
            now,
            now - AutomaticRequestPolicy.ProcessingLeaseDuration,
            now + AutomaticRequestPolicy.AskAgainAfter,
            cancellationToken);
    }

    public Task<IReadOnlyList<AutomaticRequest>> ListDueAsync(CancellationToken cancellationToken) =>
        _store.ListDueAutomaticAsync(_timeProvider.GetUtcNow(), BatchSize, cancellationToken);

    public async Task<AutomaticRequestOutcome> ExecuteAsync(
        AutomaticRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var source = AutomaticRequestPolicy.Source(request.Kind);

        // Turning a switch off settles what is still waiting of its kind: a
        // request is made only while its switch is on.
        if (!await _control.IsEnabledAsync(request.Kind, cancellationToken))
        {
            return await SettleAsync(request, AutomaticRequestOutcome.SwitchedOff, cancellationToken);
        }

        if (source is { } connectedSource ? !_fetch.IsConnected(connectedSource) : !_historyCheck.IsConnected)
        {
            return await SettleAsync(request, AutomaticRequestOutcome.Unavailable, cancellationToken);
        }

        var target = await _store.ReadAutomaticTargetAsync(request.CaseId, request.Kind, cancellationToken);
        if (target is null || !AutomaticRequestPolicy.IsNeeded(target))
        {
            return await SettleAsync(request, AutomaticRequestOutcome.NotNeeded, cancellationToken);
        }

        // A request asked again is for the work its first ask was for, not the
        // Case's current work: the target was read on it, and so are its facts.
        var work = target.AskedBeforeOn is { } askedOn
            ? WorkSelectorOf(request.CaseId, askedOn)
            : CaseWorkSelector.Current;
        var now = _timeProvider.GetUtcNow();

        // If this is a retry/recovered valuation pass and the first ask already
        // committed a paid answer to the fetch ledger, reuse that stored answer
        // directly when the vehicle registration still matches (even if the
        // month or mileage changed since) rather than asking the provider again.
        GuideValuationAnswer? storedAnswer = null;
        if (target.AskedBefore && source is { } retrySource)
        {
            storedAnswer = await _ledger.FindLatestAnswerByActorAsync(
                request.CaseId,
                retrySource,
                AutomaticRequestPolicy.Actor(request.Kind),
                cancellationToken);
        }

        CaseDataProjection? data = null;
        if (storedAnswer is not null)
        {
            if (CaseEditAuthority.IsHeld(target.EditLeaseExpiresAtUtc, now))
            {
                return await DeferAsync(request, now, isReadingWait: false, cancellationToken);
            }
        }
        else
        {
            data = await _caseData.GetAsync(request.CaseId, work, cancellationToken);
            var hasFacts = data is not null && AutomaticRequestPolicy.HasFacts(request.Kind, data);
            if (data is null || AutomaticRequestPolicy.Waits(request.Kind, target, hasFacts, now))
            {
                return await DeferAsync(
                    request,
                    now,
                    data is not null && AutomaticRequestPolicy.IsReadingWait(request.Kind, target, hasFacts, now),
                    cancellationToken);
            }
        }

        if (source is not { } valuationSource)
        {
            return await CheckHistoryAsync(request, data!, now, cancellationToken);
        }

        if (await _store.BeginAutomaticAsync(request, now, cancellationToken) is not { } claim)
        {
            return AutomaticRequestOutcome.NotRecorded;
        }

        AutomaticRequestOutcome outcome;
        GuideValuationNotValuedReason? notValuedReason;
        ExceptionDispatchInfo? unexpectedFailure = null;
        try
        {
            if (claim.AskedBefore && storedAnswer is null)
            {
                storedAnswer = await _ledger.FindLatestAnswerByActorAsync(
                    request.CaseId,
                    valuationSource,
                    AutomaticRequestPolicy.Actor(request.Kind),
                    cancellationToken);
            }

            // Beginning pinned the work the request is for, which is not always the
            // one readiness was read on: read its current facts now.
            var begunData = await _caseData.GetAsync(
                request.CaseId, WorkSelectorOf(request.CaseId, claim.WorkId), cancellationToken);

            if (storedAnswer is { RetailValue: { } storedRetail, TradeValue: { } storedTrade })
            {
                var currentRegistration = AcceptedRegistration(begunData);
                var storedRegistration = GuideValuationFetchPolicy.NormalizeRegistration(storedAnswer.Registration);
                if (!string.Equals(storedRegistration, currentRegistration, StringComparison.Ordinal))
                {
                    // The stored answer was asked for a different vehicle: do not
                    // put it on the card and do not ask the provider again; staff
                    // ask for the corrected vehicle as they do today.
                    _log?.StoredAnswerRegistrationChanged(
                        request.CaseId,
                        request.Kind,
                        storedRegistration,
                        currentRegistration);
                    return await CompleteBegunAsync(
                        request,
                        claim,
                        AutomaticRequestOutcome.Unavailable,
                        null,
                        CancellationToken.None);
                }

                outcome = await RecordStoredAnswerAsync(
                    request, claim, valuationSource, storedAnswer.Id, storedRetail, storedTrade, storedAnswer.GuideMonth);
                notValuedReason = null;
            }
            else
            {
                if (begunData is null || !AutomaticRequestPolicy.HasFacts(request.Kind, begunData))
                {
                    // The request has no accepted facts on its pinned work, so settle
                    // it as waiting without asking.
                    return await CompleteBegunAsync(
                        request,
                        claim,
                        AutomaticRequestOutcome.Waiting,
                        null,
                        CancellationToken.None);
                }

                if (AutomaticRequestPolicy.ValuationMonth(
                        valuationSource, begunData, LondonCalendar.DateAt(_timeProvider.GetUtcNow()))
                    is not { } guideMonth)
                {
                    // The work holds no accepted accident date: there is no month
                    // to value it in, so the request ends unasked and any
                    // valuation is staff-started.
                    return await CompleteBegunAsync(
                        request,
                        claim,
                        AutomaticRequestOutcome.Waiting,
                        null,
                        CancellationToken.None);
                }

                (outcome, notValuedReason) = await AskAsync(
                    request, valuationSource, claim, begunData.Version, guideMonth, cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Operator, 11 December 2026 ("Ask once more, then end"): an
            // unexpected failure after Begin never leaves the row stuck in
            // Processing. Move the row out of Processing first, then rethrow
            // with its original stack so AutomaticRequestService logs it.
            // Host shutdown cancellation is not caught here so an interrupted
            // request waits for its ten-minute lease to expire before recovery.
            unexpectedFailure = ExceptionDispatchInfo.Capture(exception);
            outcome = AutomaticRequestOutcome.Unavailable;
            notValuedReason = null;
        }

        if (unexpectedFailure is not null)
        {
            if (AutomaticRequestPolicy.AsksAgainAfterUnexpectedFailure(request.Kind, claim))
            {
                await _store.AskAgainAutomaticAsync(
                    claim,
                    _timeProvider.GetUtcNow() + AutomaticRequestPolicy.ProcessingLeaseDuration,
                    CancellationToken.None);
            }
            else
            {
                await CompleteBegunAsync(
                    request, claim, AutomaticRequestOutcome.Unavailable, null, CancellationToken.None);
            }

            unexpectedFailure.Throw();
        }

        // AskAsync answers Unavailable only when the provider could not answer:
        // a provider not connected was settled above, unasked.
        if (AutomaticRequestPolicy.AsksAgain(request.Kind, outcome, claim))
        {
            if (!await _store.AskAgainAutomaticAsync(
                claim,
                _timeProvider.GetUtcNow() + AutomaticRequestPolicy.AskAgainAfter,
                CancellationToken.None))
            {
                return AutomaticRequestOutcome.NotRecorded;
            }

            return AutomaticRequestOutcome.Waiting;
        }

        return await CompleteBegunAsync(
            request, claim, outcome, notValuedReason, CancellationToken.None);
    }

    /// <summary>The selector of a work of the Case: the primary work's id is the Case's.</summary>
    private static CaseWorkSelector WorkSelectorOf(Guid caseId, Guid workId) =>
        workId == caseId ? CaseWorkSelector.Primary : CaseWorkSelector.Current;

    private static string? AcceptedRegistration(CaseDataProjection? data)
    {
        var field = data?.Vehicle.Registration;
        var value = (field?.Confirmed ?? field?.Fact)?.Value;
        return string.IsNullOrWhiteSpace(value)
            ? null
            : GuideValuationFetchPolicy.NormalizeRegistration(value);
    }

    private async Task<(AutomaticRequestOutcome Outcome, GuideValuationNotValuedReason? NotValuedReason)> AskAsync(
        AutomaticRequest request,
        ValuationSource source,
        AutomaticRequestClaim claim,
        long caseVersion,
        DateOnly guideMonth,
        CancellationToken cancellationToken)
    {
        var actor = AutomaticRequestPolicy.Actor(request.Kind);
        var operationKey = $"automatic-guide-valuation:{Guid.NewGuid():N}";
        GuideValuationQuote quote;
        try
        {
            quote = await _fetch.ExecuteAsync(
                new(
                    request.CaseId,
                    caseVersion,
                    actor,
                    operationKey,
                    // System work claims no edit lease.
                    string.Empty,
                    source,
                    guideMonth)
                {
                    // The work the request began on, whichever is current now.
                    Work = WorkSelectorOf(request.CaseId, claim.WorkId),
                },
                cancellationToken);
        }
        catch (GuideValuationNotValuedException notValued)
        {
            // The provider's own reason is kept with the outcome, not dropped.
            return (AutomaticRequestOutcome.NotValued, notValued.Reason);
        }
        catch (GuideValuationProviderUnavailableException)
        {
            return (AutomaticRequestOutcome.Unavailable, null);
        }
        catch (GuideValuationAlreadyFetchedException)
        {
            // The work's card holds the source's answer for this month and these
            // vehicle facts, or the source is answering now.
            return (AutomaticRequestOutcome.NotNeeded, null);
        }
        catch (GuideValuationFactsMissingException)
        {
            // The facts went between the readiness read and the fetch's own:
            // nothing was asked, and the request ends as for a Case with none.
            return (AutomaticRequestOutcome.Waiting, null);
        }
        catch (StaleVehicleAnswerException)
        {
            return (AutomaticRequestOutcome.NotRecorded, null);
        }

        // If MarkAnsweredAsync returned null, this pass lost its fetch-ledger
        // claim (e.g. a slow original finishing after takeover); never record
        // an untied card over a replacement pass.
        if (quote.AnswerId is null)
        {
            return (AutomaticRequestOutcome.NotRecorded, null);
        }

        return (
            await RecordStoredAnswerAsync(
                request, claim, source, quote.AnswerId.Value, quote.RetailValue, quote.TradeValue, quote.GuideMonth),
            null);
    }

    private async Task<AutomaticRequestOutcome> RecordStoredAnswerAsync(
        AutomaticRequest request,
        AutomaticRequestClaim claim,
        ValuationSource source,
        Guid answerId,
        decimal retailValue,
        decimal tradeValue,
        DateOnly guideMonth)
    {
        var actor = AutomaticRequestPolicy.Actor(request.Kind);
        var operationKey = $"automatic-guide-valuation:{Guid.NewGuid():N}";
        var now = _timeProvider.GetUtcNow();
        var recordedAt = LondonCalendar.TimeAt(now);
        var card = ValuationPolicy.ValidateGuideEntry(
            actor,
            new ValuationDetails(
                source,
                DateOnly.FromDateTime(recordedAt),
                TimeOnly.FromDateTime(recordedAt),
                // A guide card carries no mileage: the Case's own is used.
                null,
                retailValue,
                tradeValue,
                guideMonth,
                answerId));
        return await _store.RecordAutomaticAsync(
                request.CaseId, claim.WorkId, actor, operationKey, card, now, claim, CancellationToken.None)
            ? AutomaticRequestOutcome.Recorded
            : AutomaticRequestOutcome.NotRecorded;
    }

    /// <summary>
    /// Run Experian check, asked by the system. The edit lease
    /// is claimed before the request is marked asked, so a lease claimed by
    /// someone else first leaves the request waiting and unasked; once marked,
    /// Experian is asked once and the lease is given back whatever it answered.
    /// </summary>
    private async Task<AutomaticRequestOutcome> CheckHistoryAsync(
        AutomaticRequest request,
        CaseDataProjection data,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var actor = AutomaticRequestPolicy.Actor(request.Kind);
        var operationKey = $"automatic-vehicle-history-check:{Guid.NewGuid():N}";
        OneCommandEditClaim claim;
        try
        {
            claim = await _editAuthority.ClaimAsync(
                request.CaseId,
                isTriageCase: false,
                data.Version,
                actor,
                OneCommandEditAuthority.DeriveOperationKey(operationKey, ":lease"),
                cancellationToken);
        }
        catch (Exception exception) when (exception is CaseEditLeaseConflictException or CaseVersionConflictException)
        {
            // Someone took the lease, or the Case moved, since it was read.
            return await DeferAsync(request, nowUtc, isReadingWait: false, cancellationToken);
        }

        try
        {
            if (await _store.BeginAutomaticAsync(request, nowUtc, cancellationToken) is not { } requestClaim)
            {
                return AutomaticRequestOutcome.NotRecorded;
            }

            AutomaticRequestOutcome outcome;
            ExceptionDispatchInfo? unexpectedFailure = null;
            try
            {
                outcome = await RunHistoryCheckAsync(request.CaseId, data, claim, actor, operationKey, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // A paid history check is asked once only; settle as Unavailable
                // rather than stranding the row in Processing, then rethrow with
                // its original stack so AutomaticRequestService logs it.
                unexpectedFailure = ExceptionDispatchInfo.Capture(exception);
                outcome = AutomaticRequestOutcome.Unavailable;
            }

            var settled = await CompleteBegunAsync(request, requestClaim, outcome, null, CancellationToken.None);
            unexpectedFailure?.Throw();
            return settled;
        }
        finally
        {
            await ReleaseAsync(claim, actor);
        }
    }

    private async Task<AutomaticRequestOutcome> RunHistoryCheckAsync(
        Guid caseId,
        CaseDataProjection data,
        OneCommandEditClaim claim,
        ActionActor actor,
        string operationKey,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _historyCheck.ExecuteAsync(
                    new(
                        caseId,
                        claim.Version,
                        actor,
                        operationKey,
                        claim.Token,
                        RunVehicleHistoryCheck.AcceptedRegistration(data)!),
                    cancellationToken) == VehicleHistoryCheckOutcome.NotFound
                ? AutomaticRequestOutcome.NotValued
                : AutomaticRequestOutcome.Recorded;
        }
        catch (VehicleHistoryCheckUnavailableException)
        {
            return AutomaticRequestOutcome.Unavailable;
        }
        catch (Exception exception) when (exception is CaseEditLeaseExpiredException
            or CaseEditLeaseConflictException
            or CaseVersionConflictException
            or CaseTerminalMutationException
            or CaseArchivedException
            or StaleVehicleAnswerException
            or AcceptedVehicleRegistrationConflictException)
        {
            // The save refused: staff took the lease over, or the Case closed
            // or changed its registration, while Experian answered.
            return AutomaticRequestOutcome.NotRecorded;
        }
    }

    /// <summary>
    /// Gives the lease back. The Automation Actor's write keeps its lease, so
    /// there is one to give; a lease staff took over meanwhile is theirs, and
    /// one that cannot be given back lapses by itself.
    /// </summary>
    private async Task ReleaseAsync(OneCommandEditClaim claim, ActionActor actor)
    {
        try
        {
            await _editAuthority.ReleaseAsync(
                claim,
                actor,
                OneCommandEditAuthority.DeriveOperationKey(claim.OperationKey, ":release"),
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is CaseEditLeaseExpiredException or CaseEditLeaseConflictException)
        {
            // The lease is no longer this request's to give back.
        }
    }

    private async Task<AutomaticRequestOutcome> DeferAsync(
        AutomaticRequest request,
        DateTimeOffset nowUtc,
        bool isReadingWait,
        CancellationToken cancellationToken)
    {
        return await _store.DeferAutomaticAsync(
            request, nowUtc + AutomaticRequestPolicy.Wait, isReadingWait, cancellationToken)
            ? AutomaticRequestOutcome.Waiting
            : AutomaticRequestOutcome.NotRecorded;
    }

    private async Task<AutomaticRequestOutcome> SettleAsync(
        AutomaticRequest request,
        AutomaticRequestOutcome outcome,
        CancellationToken cancellationToken)
    {
        return await _store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Pending,
            null,
            outcome,
            null,
            _timeProvider.GetUtcNow(),
            cancellationToken)
            ? outcome
            : AutomaticRequestOutcome.NotRecorded;
    }

    private async Task<AutomaticRequestOutcome> CompleteBegunAsync(
        AutomaticRequest request,
        AutomaticRequestClaim claim,
        AutomaticRequestOutcome outcome,
        GuideValuationNotValuedReason? notValuedReason,
        CancellationToken cancellationToken) =>
        await _store.CompleteAutomaticAsync(
            request,
            AutomaticRequestPhase.Processing,
            claim,
            outcome,
            notValuedReason,
            _timeProvider.GetUtcNow(),
            cancellationToken)
            ? outcome
            : AutomaticRequestOutcome.NotRecorded;
}
