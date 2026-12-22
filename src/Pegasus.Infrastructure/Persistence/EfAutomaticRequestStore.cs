using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// A Case's automatic requests: one external work item per kind whose
/// Administrator switch is on recorded by Case creation in the creation's own,
/// transaction and beside its automatic vehicle lookup. Each operation key names
/// the kind and the Case, and the key is unique, so a replayed creation or any
/// later path cannot record a second. The Web host runs them (<see
/// cref="RunAutomaticRequest"/>); the Worker's dispatch leaves them alone.
/// </summary>
internal sealed class EfAutomaticRequestStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    DashboardReaderGate? dashboardReaderGate = null) : IAutomaticRequestStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The code a request waiting for its one ask again carries
    /// (<see cref="AskAgainAutomaticAsync"/>): the outcome it is asked again for.
    /// </summary>
    private const string AskedAgainCode = nameof(AutomaticRequestOutcome.Unavailable);

    /// <summary>
    /// Every automatic request's external work kind: the Web host's own work,
    /// which the Worker never dispatches and which never holds up an archive.
    /// </summary>
    internal static readonly string[] WorkKinds =
        [.. Enum.GetValues<AutomaticRequestKind>().Select(WorkKind)];

    /// <summary>Automatic valuation kinds eligible for the one ask again on unexpected failure or crash recovery.</summary>
    private static readonly string[] ValuationWorkKinds =
    [
        ExternalWorkKinds.GuideValuation,
        ExternalWorkKinds.BregoGuideValuation,
        ExternalWorkKinds.CazanaGuideValuation,
        ExternalWorkKinds.CapGuideValuation,
    ];

    /// <summary>The external work kind of each automatic request; Glass's keeps the one its waiting rows carry.</summary>
    internal static string WorkKind(AutomaticRequestKind kind) => kind switch
    {
        AutomaticRequestKind.GlassesValuation => ExternalWorkKinds.GuideValuation,
        AutomaticRequestKind.BregoValuation => ExternalWorkKinds.BregoGuideValuation,
        AutomaticRequestKind.CazanaValuation => ExternalWorkKinds.CazanaGuideValuation,
        AutomaticRequestKind.CapValuation => ExternalWorkKinds.CapGuideValuation,
        AutomaticRequestKind.VehicleHistoryCheck => ExternalWorkKinds.VehicleHistoryCheck,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The automatic request kind is unknown."),
    };

    /// <summary>The automatic request kind an external work kind records.</summary>
    internal static AutomaticRequestKind RequestKind(string workKind) => workKind switch
    {
        ExternalWorkKinds.GuideValuation => AutomaticRequestKind.GlassesValuation,
        ExternalWorkKinds.BregoGuideValuation => AutomaticRequestKind.BregoValuation,
        ExternalWorkKinds.CazanaGuideValuation => AutomaticRequestKind.CazanaValuation,
        ExternalWorkKinds.CapGuideValuation => AutomaticRequestKind.CapValuation,
        ExternalWorkKinds.VehicleHistoryCheck => AutomaticRequestKind.VehicleHistoryCheck,
        _ => throw new ArgumentOutOfRangeException(nameof(workKind), workKind, "The external work kind is not an automatic request."),
    };

    /// <summary>
    /// The one operation key a Case's automatic request of a kind carries.
    /// Glass's keeps the key its existing rows carry.
    /// </summary>
    internal static string OperationKey(AutomaticRequestKind kind, Guid caseId) => kind switch
    {
        AutomaticRequestKind.GlassesValuation => $"guide-valuation:auto:{caseId:N}",
        AutomaticRequestKind.BregoValuation => $"guide-valuation:auto:brego:{caseId:N}",
        AutomaticRequestKind.CazanaValuation => $"guide-valuation:auto:cazana:{caseId:N}",
        AutomaticRequestKind.CapValuation => $"guide-valuation:auto:cap:{caseId:N}",
        AutomaticRequestKind.VehicleHistoryCheck => $"vehicle-history-check:auto:{caseId:N}",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The automatic request kind is unknown."),
    };

    /// <summary>
    /// Adds the Case's automatic requests to <paramref name="context"/>, one for
    /// each switch that is on, inside the creation's transaction; nothing is
    /// saved here. Every switch is read in one statement, so creation reads no
    /// more than it did with one switch. A Case created while a switch is off
    /// has no request of that kind.
    /// </summary>
    internal static async Task EnqueueForCaseAsync(
        PegasusDbContext context,
        Guid caseId,
        CaseEntity? caseEntity,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var switches = await EfSendToAiControlStore.ReadAutomaticAsync(context, cancellationToken);
        foreach (var kind in Enum.GetValues<AutomaticRequestKind>())
        {
            if (!switches[kind])
            {
                continue;
            }

            context.ExternalWorkItems.Add(new ExternalWorkItemEntity
            {
                Id = Guid.NewGuid(),
                CaseId = caseId,
                Case = caseEntity,
                Kind = WorkKind(kind),
                OperationKey = OperationKey(kind, caseId),
                State = ExternalWorkStatePersistence.Pending,
                AttemptCount = 0,
                DueAtUtc = nowUtc,
            });
        }
    }

    public async Task<IReadOnlyList<AutomaticRequest>> ListDueAutomaticAsync(
        DateTimeOffset nowUtc,
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var due = await context.ExternalWorkItems.AsNoTracking()
            .Where(item => WorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Pending
                && item.CaseId != null
                && item.DueAtUtc <= nowUtc)
            .OrderBy(item => item.DueAtUtc)
            .ThenBy(item => item.Id)
            .Take(maximumItems)
            .Select(item => new
            {
                item.Id,
                CaseId = item.CaseId!.Value,
                item.Kind,
                item.DueAtUtc,
                item.AttemptCount,
                item.FailureCode
            })
            .ToListAsync(cancellationToken);
        return [.. due.Select(item => new AutomaticRequest(
            item.Id, item.CaseId, RequestKind(item.Kind), item.DueAtUtc, item.AttemptCount, item.FailureCode))];
    }

    public async Task<AutomaticRequestTarget?> ReadAutomaticTargetAsync(
        Guid caseId,
        AutomaticRequestKind kind,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        return workflow is null
            ? null
            : await TargetAsync(context, workflow, kind, cancellationToken);
    }

    public async Task<bool> DeferAutomaticAsync(
        AutomaticRequest request,
        DateTimeOffset dueAtUtc,
        bool isReadingWait,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var waiting = context.ExternalWorkItems
            .Where(item => item.Id == request.WorkItemId
                && WorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Pending
                && item.DueAtUtc == request.DueAtUtc
                && item.AttemptCount == request.AttemptCount
                && item.FailureCode == request.FailureCode);
        // A wait for the Case's files to be read is counted in AttemptCount,
        // which nothing else raises before the request starts.
        var counted = isReadingWait ? 1 : 0;
        return await waiting.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(item => item.DueAtUtc, dueAtUtc)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount + counted),
            cancellationToken) == 1;
    }

    public async Task<AutomaticRequestClaim?> BeginAutomaticAsync(
        AutomaticRequest request, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The work the request is made for is the Case's current work as it
        // starts, which is the work its ask values; the work that is current
        // when it settles may be another. A request asked again keeps the work
        // its first ask began on.
        var row = await context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.Id == request.WorkItemId && WorkKinds.Contains(item.Kind))
            .Select(item => new { item.CaseId, item.WorkId, item.FailureCode })
            .SingleOrDefaultAsync(cancellationToken);
        Guid? workId = row is null
            ? null
            : IsAskedAgain(row.FailureCode) && row.WorkId is { } askedOn
                ? askedOn
                : row.CaseId is { } id
                    ? await CaseWorkScope.CurrentIdAsync(context, id, cancellationToken)
                    : null;
        // Processing holds a ten-minute lease matching GuideValuationFetchPolicy.ClaimDuration
        // so an in-flight call is never raced while a crashed or restarted host's row
        // can be recovered once the lease expires.
        var leaseToken = Guid.NewGuid().ToString("N");
        var leaseExpiresAtUtc = nowUtc + AutomaticRequestPolicy.ProcessingLeaseDuration;
        var begun = await context.ExternalWorkItems
            .Where(item => item.Id == request.WorkItemId
                && WorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Pending
                && item.DueAtUtc == request.DueAtUtc
                && item.DueAtUtc <= nowUtc
                && item.AttemptCount == request.AttemptCount
                && item.FailureCode == request.FailureCode)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Processing)
                    .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                    .SetProperty(item => item.WorkId, workId)
                    .SetProperty(item => item.DueAtUtc, nowUtc)
                    .SetProperty(item => item.LeaseToken, leaseToken)
                    .SetProperty(item => item.LeaseExpiresAtUtc, leaseExpiresAtUtc),
                cancellationToken) == 1;
        return begun && workId is { } pinned
            ? new AutomaticRequestClaim(
                request.WorkItemId, pinned, IsAskedAgain(request.FailureCode), request.FailureCode,
                nowUtc, request.AttemptCount + 1, leaseToken)
            : null;
    }

    public async Task<bool> AskAgainAutomaticAsync(
        AutomaticRequestClaim claim,
        DateTimeOffset dueAtUtc,
        CancellationToken cancellationToken)
    {
        if (claim.AskedBefore)
        {
            return false;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The asked request waits again, carrying the outcome it is asked
        // again for, which no waiting request carries otherwise: the target
        // read takes it as asked before, so the next ask settles, and the
        // ask again keeps the work it began on (WorkId is left as it is). Beginning
        // counted the ask in AttemptCount; it is given back here, so
        // AttemptCount counts only the waits for the Case's files and the ask
        // again spends none of ReadingWaitLimit. A settled or recovered request
        // (different LeaseToken or already AskedAgainCode) is never moved.
        return await context.ExternalWorkItems
            .Where(item => item.Id == claim.WorkItemId
                && ValuationWorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Processing
                && item.WorkId == claim.WorkId
                && item.FailureCode == claim.FailureCode
                && item.FailureCode != AskedAgainCode
                && item.DueAtUtc == claim.DueAtUtc
                && item.AttemptCount == claim.AttemptCount
                && item.LeaseToken == claim.LeaseToken)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Pending)
                    .SetProperty(item => item.DueAtUtc, dueAtUtc)
                    .SetProperty(item => item.FailureCode, AskedAgainCode)
                    .SetProperty(item => item.AttemptCount, item => item.AttemptCount > 0 ? item.AttemptCount - 1 : 0)
                    .SetProperty(item => item.LeaseToken, (string?)null)
                    .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null),
                cancellationToken) == 1;
    }

    public async Task<int> RecoverStaleProcessingAsync(
        DateTimeOffset nowUtc,
        DateTimeOffset staleBeforeUtc,
        DateTimeOffset askAgainDueAtUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // 1. Settle directly to Completed + Unavailable (never ask again):
        //    - any legacy row with no lease (written before leases existed, past staleBeforeUtc),
        //    - any expired second-ask valuation (FailureCode == Unavailable), and
        //    - any expired history check (asked once only).
        var ended = await context.ExternalWorkItems
            .Where(item => WorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Processing
                && ((item.LeaseExpiresAtUtc == null && item.DueAtUtc <= staleBeforeUtc)
                    || (item.LeaseExpiresAtUtc != null
                        && item.LeaseExpiresAtUtc <= nowUtc
                        && (!ValuationWorkKinds.Contains(item.Kind)
                            || item.FailureCode == AskedAgainCode))))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Completed)
                    .SetProperty(item => item.FailureCode, AskedAgainCode)
                    .SetProperty(item => item.FailureReason, (string?)null)
                    .SetProperty(item => item.LeaseToken, (string?)null)
                    .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken);

        // 2. Move any expired leased first-ask valuation atomically back to
        //    Pending marked as asked before, due at askAgainDueAtUtc so the
        //    ten-minute fetch-ledger Asking claim has lapsed before retry.
        var requeued = await context.ExternalWorkItems
            .Where(item => ValuationWorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Processing
                && item.LeaseExpiresAtUtc != null
                && item.LeaseExpiresAtUtc <= nowUtc
                && (item.FailureCode == null || item.FailureCode != AskedAgainCode))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Pending)
                    .SetProperty(item => item.DueAtUtc, askAgainDueAtUtc)
                    .SetProperty(item => item.FailureCode, AskedAgainCode)
                    .SetProperty(item => item.AttemptCount, item => item.AttemptCount > 0 ? item.AttemptCount - 1 : 0)
                    .SetProperty(item => item.LeaseToken, (string?)null)
                    .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null),
                cancellationToken);

        return ended + requeued;
    }

    public async Task<AutomaticRequestSettlement?> ReadSettledAutomaticAsync(
        Guid caseId,
        AutomaticRequestKind kind,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        var operationKey = OperationKey(kind, caseId);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // One seek on the request's unique key, with the selected work in the
        // same command.
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var settled = await context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.OperationKey == operationKey
                && WorkKinds.Contains(item.Kind)
                && item.State == ExternalWorkStatePersistence.Completed
                && item.WorkId != null
                && selectedWorkIds.Contains(item.WorkId.Value))
            .Select(item => new { item.FailureCode, item.FailureReason })
            .SingleOrDefaultAsync(cancellationToken);
        if (settled is null)
        {
            return null;
        }

        // A recorded request stores no code; a code this version does not
        // know (an earlier outcome's) is no settlement it can describe.
        AutomaticRequestOutcome outcome;
        if (settled.FailureCode is null)
        {
            outcome = AutomaticRequestOutcome.Recorded;
        }
        else if (!Enum.TryParse(settled.FailureCode, ignoreCase: false, out outcome)
            || !Enum.IsDefined(outcome))
        {
            return null;
        }

        GuideValuationNotValuedReason? reason =
            Enum.TryParse<GuideValuationNotValuedReason>(settled.FailureReason, ignoreCase: false, out var typed)
            && Enum.IsDefined(typed)
                ? typed
                : null;
        return new(outcome, reason);
    }

    public async Task<bool> CompleteAutomaticAsync(
        AutomaticRequest requestSnapshot,
        AutomaticRequestPhase expectedPhase,
        AutomaticRequestClaim? claim,
        AutomaticRequestOutcome outcome,
        GuideValuationNotValuedReason? notValuedReason,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var expectedState = expectedPhase switch
        {
            AutomaticRequestPhase.Pending => ExternalWorkStatePersistence.Pending,
            AutomaticRequestPhase.Processing => ExternalWorkStatePersistence.Processing,
            _ => throw new ArgumentOutOfRangeException(nameof(expectedPhase), expectedPhase, "The automatic request phase is unknown."),
        };
        if ((expectedPhase == AutomaticRequestPhase.Processing) != (claim is not null))
        {
            throw new ArgumentException(
                "Only a processing automatic request has a claim.", nameof(claim));
        }

        string? code = outcome == AutomaticRequestOutcome.Recorded ? null : outcome.ToString();
        // The typed reason is kept only with the outcome it explains.
        string? reason = outcome == AutomaticRequestOutcome.NotValued ? notValuedReason?.ToString() : null;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The work the request was made for is the one it began on; a request
        // settled unasked, which never began, records the Case's current work.
        var workId = claim?.WorkId;
        if (expectedPhase == AutomaticRequestPhase.Pending)
        {
            var caseId = await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.Id == requestSnapshot.WorkItemId && WorkKinds.Contains(item.Kind))
                .Select(item => item.CaseId)
                .SingleOrDefaultAsync(cancellationToken);
            workId = caseId is { } id
                ? await CaseWorkScope.CurrentIdAsync(context, id, cancellationToken)
                : null;
        }
        var request = context.ExternalWorkItems
            .Where(item => item.Id == requestSnapshot.WorkItemId
                && WorkKinds.Contains(item.Kind)
                && item.State == expectedState);
        if (claim is { } expectedClaim)
        {
            request = request.Where(item => item.Id == expectedClaim.WorkItemId
                && item.WorkId == expectedClaim.WorkId
                && item.DueAtUtc == expectedClaim.DueAtUtc
                && item.AttemptCount == expectedClaim.AttemptCount
                && item.FailureCode == expectedClaim.FailureCode
                && item.LeaseToken == expectedClaim.LeaseToken);
        }
        else
        {
            request = request.Where(item => item.DueAtUtc == requestSnapshot.DueAtUtc
                && item.AttemptCount == requestSnapshot.AttemptCount
                && item.FailureCode == requestSnapshot.FailureCode
                && item.DueAtUtc <= nowUtc);
        }

        return await request.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, ExternalWorkStatePersistence.Completed)
                    .SetProperty(item => item.FailureCode, code)
                    .SetProperty(item => item.FailureReason, reason)
                    .SetProperty(item => item.WorkId, item => item.WorkId ?? workId)
                    .SetProperty(item => item.LeaseToken, (string?)null)
                    .SetProperty(item => item.LeaseExpiresAtUtc, (DateTimeOffset?)null)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken) == 1;
    }

    /// <summary>
    /// A valuation's card, recorded as system work under the Case's workflow
    /// lock: the Case must still be open and its current work hold no
    /// card of the source, so a card staff recorded while the provider answered
    /// stands; the card is recorded as a Save records it, the version advances,
    /// and whoever holds the lease keeps it.
    /// </summary>
    public async Task<bool> RecordAutomaticAsync(
        Guid caseId,
        Guid workId,
        ActionActor actor,
        string operationKey,
        ValuationDetails card,
        DateTimeOffset nowUtc,
        AutomaticRequestClaim? claim,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        var details = ValuationPolicy.ValidateGuideEntry(actor, card);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        if (claim is not null)
        {
            var ownsLease = await context.ExternalWorkItems.AsNoTracking().AnyAsync(
                item => item.Id == claim.WorkItemId
                    && item.State == ExternalWorkStatePersistence.Processing
                    && item.WorkId == workId
                    && item.LeaseToken == claim.LeaseToken,
                cancellationToken);
            if (!ownsLease)
            {
                return false;
            }
        }
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        // The Case's works are tracked, so the card added to the begun work is
        // fixed up to it, and a work that is not the Case's is refused.
        var worksOfTheCase = await context.ActiveCaseWorks
            .Where(work => work.CaseId == caseId)
            .ToListAsync(cancellationToken);
        if (workflow is null
            || worksOfTheCase.All(work => work.Id != workId)
            || (details.PricedAtFetchId is { } answerId
                && !await ValuationRegistrationGuard.AnswerMatchesAsync(context, caseId, workId, answerId, cancellationToken))
            || !AutomaticRequestPolicy.IsNeeded(
                await SourceTargetAsync(context, workflow, details.Source, cancellationToken, workId)))
        {
            return false;
        }

        var recorded = await EfValuationStore.RecordGuideEntriesAsync(
            context, workflow, workId, actor, operationKey, [details], nowUtc, cancellationToken);
        await EfValuationStore.MarkStaleIfNeededAsync(
            context, caseId, workId, recorded.Before, recorded.After, nowUtc, cancellationToken);
        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        var valuation = EfValuationStore.Map(recorded.Written.Single());
        CaseMutationHistory.Add(
            context,
            workflow,
            actor,
            operationKey,
            "Valuation recorded.",
            "valuation_created",
            CaseOperationReplay.Hash(JsonSerializer.Serialize(details, SerializerOptions)),
            beforeVersion,
            workflow.Version,
            "{}",
            JsonSerializer.Serialize(new { Valuation = valuation }, SerializerOptions),
            $"{ValuationPolicy.PolicyKey}/v{ValuationPolicy.PolicyVersion}",
            nowUtc);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<AutomaticRequestTarget> TargetAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        AutomaticRequestKind kind,
        CancellationToken cancellationToken)
    {
        if (AutomaticRequestPolicy.Source(kind) is not { } source)
        {
            return await HistoryCheckTargetAsync(context, workflow, cancellationToken);
        }

        var operationKey = OperationKey(kind, workflow.CaseId);
        var request = await context.ExternalWorkItems.AsNoTracking()
            .Where(item => item.OperationKey == operationKey && WorkKinds.Contains(item.Kind))
            .Select(item => new { item.AttemptCount, item.FailureCode, item.WorkId })
            .SingleOrDefaultAsync(cancellationToken);
        // A request asked again is for the work its first ask began on, so
        // whether it is still needed is read on that work, not the current one.
        var askedOn = request is not null && IsAskedAgain(request.FailureCode) ? request.WorkId : null;
        var target = (await SourceTargetAsync(context, workflow, source, cancellationToken, askedOn)) with
        {
            AskedBeforeOn = askedOn,
        };
        // Only a valuation that still asks is held for the Case's files.
        if (!AutomaticRequestPolicy.IsNeeded(target))
        {
            return target;
        }

        var attempts = request?.AttemptCount ?? 0;
        // The files are read only while the wait still counts them: once the
        // ten checks are spent the policy ignores the answer, so it is not asked.
        return target with
        {
            DocumentsUnread = attempts < AutomaticRequestPolicy.ReadingWaitLimit
                && await HasUnreadDocumentsAsync(context, workflow, cancellationToken),
            ReadingWaits = attempts,
        };
    }

    /// <summary>
    /// Whether a file that arrived with the Case has no reading outcome yet:
    /// the receipt's custody work has not finished (its files have no versions
    /// yet), or a current, not removed version of the Case's own documents (not a
    /// picture: while the dashboard reader is off a picture counts as read),
    /// still filing or filed, found by the hash of its bytes among the files of
    /// the receipt that created the Case (as the original report is found), whose
    /// <see cref="DocumentVersionEntity.IsRecognisedEstimate"/> is still null; and,
    /// with the dashboard reader on, a photograph of that receipt whose dashboard
    /// work item has not completed or failed.
    /// That is the one durable per-file reading outcome there is; the Worker's
    /// estimate recognition records it for every such version, whatever the
    /// file. Mail intake records a hash in capitals and custody in lower case.
    /// </summary>
    private async Task<bool> HasUnreadDocumentsAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CancellationToken cancellationToken)
    {
        if (workflow.Case.OriginIntakeReceiptId is not { } receiptId)
        {
            return false;
        }

        // The receipt's files are filed as case documents when its custody work
        // completes (EfQueuedCustodyProcessor records each as a confirmed
        // version), so until that work has finished, completed or failed, a file
        // that arrived with the Case may have no version yet and is unread.
        if (await context.CaseIntakeLinks.AsNoTracking().AnyAsync(
                link => link.IntakeReceiptId == receiptId
                    && link.CaseId == workflow.CaseId
                    && link.CustodyWork.State != ExternalWorkStatePersistence.Completed
                    && link.CustodyWork.State != ExternalWorkStatePersistence.Failed,
                cancellationToken))
        {
            return true;
        }

        // With the dashboard reader switched on (the setting as it stands now:
        // an item queued while it was on is not waited for once it is off), a
        // photograph of the origin receipt is read by its own work item (key
        // dashboard:{case}:{asset}:{event}) until that item completes or fails.
        // A later receipt's picture on the same Case does not hold the first ask.
        List<string> unfinishedPhotos = [];
        if (dashboardReaderGate is { Enabled: true })
        {
            unfinishedPhotos = await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.CaseId == workflow.CaseId
                    && item.Kind == ExternalWorkKinds.DashboardPhoto
                    && item.State != ExternalWorkStatePersistence.Completed
                    && item.State != ExternalWorkStatePersistence.Failed)
                .Select(item => item.OperationKey)
                .ToListAsync(cancellationToken);
        }

        // The receipt's files, read once for the photograph check and the hashes.
        var receiptAssets = await context.Set<IntakeAssetEntity>().AsNoTracking()
            .Where(asset => asset.IntakeReceiptId == receiptId)
            .Select(asset => new { asset.Id, asset.ContentHash })
            .ToListAsync(cancellationToken);
        if (unfinishedPhotos.Count > 0)
        {
            var originAssets = receiptAssets.Select(asset => asset.Id).ToHashSet();
            foreach (var key in unfinishedPhotos)
            {
                if (EfDashboardPhotoWorkStore.TryParseKey(key, out var keyCaseId, out var assetId)
                    && keyCaseId == workflow.CaseId
                    && originAssets.Contains(assetId))
                {
                    return true;
                }
            }
        }

        var hashes = receiptAssets
            .Select(asset => asset.ContentHash.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (hashes.Count == 0)
        {
            return false;
        }

        // The hashes are compared here, ignoring case, so the comparison does
        // not depend on the database's collation.
        var unread = await (
            from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
            join version in context.Set<DocumentVersionEntity>().AsNoTracking()
                on occurrence.VersionId equals version.Id
            join document in context.Set<CaseDocumentEntity>().AsNoTracking()
                on version.DocumentId equals document.Id
            where occurrence.CaseId == workflow.CaseId
                // A file still being filed is not yet read; one that failed to
                // file never will be, and so is not waited for.
                && version.CustodyStatus != DocumentCustodyStatus.Failed
                && occurrence.SemanticRole != DocumentSemanticRole.Image
                && version.IsCurrent
                && !version.IsLogicallyRemoved
                && version.IsRecognisedEstimate == null
                && document.CustodySubfolder == null
            select version.Sha256).ToListAsync(cancellationToken);
        return unread.Exists(hash => hashes.Contains(hash.Trim().ToLowerInvariant()));
    }

    /// <summary>Whether a request's code marks it as waiting for its one ask again.</summary>
    private static bool IsAskedAgain(string? failureCode) =>
        string.Equals(failureCode, AskedAgainCode, StringComparison.Ordinal);

    /// <summary>A valuation's answer is a card of its source on the current work.</summary>
    private static async Task<AutomaticRequestTarget> SourceTargetAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ValuationSource source,
        CancellationToken cancellationToken,
        Guid? pinnedWorkId = null)
    {
        var workId = pinnedWorkId
            ?? await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        var sourceName = source.ToString();
        return new(
            IsOpen(workflow),
            await VehicleRegistrationChanges.CurrentValuations(context, context.CaseValuations).AnyAsync(
                item => item.WorkId == workId && item.Source == sourceName,
                cancellationToken),
            workflow.EditLeaseExpiresAtUtc,
            AcceptsAssessment(workflow));
    }

    /// <summary>
    /// The history check's answer is Vehicle history text on the current work:
    /// text that already holds words is never replaced by the automatic check.
    /// </summary>
    private static async Task<AutomaticRequestTarget> HistoryCheckTargetAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CancellationToken cancellationToken)
    {
        var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        var historyValues = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId && item.FieldPath == AssessmentVocabulary.HistoryCheck)
            .Select(item => item.Value)
            .ToListAsync(cancellationToken);
        return new(
            IsOpen(workflow),
            historyValues.Exists(value => !string.IsNullOrWhiteSpace(value)),
            workflow.EditLeaseExpiresAtUtc,
            AcceptsAssessment(workflow));
    }

    /// <summary>The state the assessment save accepts, read from the workflow row already loaded.</summary>
    private static bool AcceptsAssessment(CaseWorkflowEntity workflow) =>
        AssessmentPolicy.IsWritableState(Enum.Parse<CaseLifecycleState>(workflow.State));

    private static bool IsOpen(CaseWorkflowEntity workflow) =>
        workflow.ArchivedAtUtc is null
        && !CaseLifecycleRules.IsTerminal(Enum.Parse<CaseLifecycleState>(workflow.State));
}
