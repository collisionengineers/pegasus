using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed partial class EfCreateAuditStore
{
    internal const string UndoEventKind = "audit_undone";

    private sealed record PrimaryStanding(
        string State,
        string? DueState,
        DateTimeOffset? NextChaseAtUtc,
        DateTimeOffset? HeldAtUtc,
        long? RemainingChaseIntervalTicks,
        string? MissingMaterialReason);

    public Task<UndoAuditResult> UndoAsync(UndoAuditRequest request, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => UndoOnceAsync(request, token), cancellationToken);

    async Task<UndoAuditResult?> IUndoAuditStore.FindCallerReplayAsync(
        Guid caseId, string operationKey, string callerRequestHash, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await CaseOperationReplay.FindCallerReplayAsync(
                context, caseId, operationKey, null, callerRequestHash, cancellationToken)
            ? await ReadUndoneAsync(context, caseId, operationKey, cancellationToken)
            : null;
    }

    /// <summary>What an Undo audit committed, with the replacement documents recorded since.</summary>
    private static async Task<UndoAuditResult> ReadUndoneAsync(
        PegasusDbContext context, Guid caseId, string operationKey, CancellationToken cancellationToken)
    {
        var json = await History(context, caseId, UndoEventKind, operationKey)
            .Select(row => row.AfterJson).SingleAsync(cancellationToken);
        var committed = JsonSerializer.Deserialize<UndoAuditResult>(json!)
            ?? throw new InvalidDataException("Missing committed Undo audit result.");
        var (observed, documents) = await ReadReplacementAsync(
            context, caseId, committed.Intent,
            kind => AuditReplacementKeys.ForUndo(committed.AuditWorkId, kind), cancellationToken);
        return committed with { IsReplay = true, Observed = observed, ReplacementDocuments = documents };
    }

    private async Task<UndoAuditResult> UndoOnceAsync(UndoAuditRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caseId = request.CaseId;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);

        var fingerprint = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            request.CaseId, request.AuditWorkId, request.ExpectedVersion,
            request.Actor.Kind, request.Actor.SubjectId, request.Reason,
            request.ContinuesSession, request.RendersReplacement,
            request.ConfirmsReplacement, request.ConfirmedReplacement
        }));
        if (await FindEventAsync(context, caseId, request.OperationKey, cancellationToken) is { } replay)
        {
            if (replay.EventType != UndoEventKind || !CaseOperationReplay.FixedTimeEquals(replay.RequestHash, fingerprint))
            {
                throw new CaseOperationConflictException(caseId, request.OperationKey);
            }

            var committed = await ReadUndoneAsync(context, caseId, request.OperationKey, cancellationToken);
            var retainedToken = await RetainedTokenAsync(context, request, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return committed with { RetainedSessionToken = retainedToken };
        }

        var now = timeProvider.GetUtcNow();
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken)
            ?? throw new KeyNotFoundException("The case was not found.");
        CaseMutationGuard.Require(workflow, request.Actor, request.ExpectedVersion, request.EditLeaseToken, now);
        var works = await context.ActiveCaseWorks.Where(work => work.CaseId == caseId).ToListAsync(cancellationToken);
        var audit = works.SingleOrDefault(item => item.Kind == CaseWorkKinds.Audit);
        if (audit is null || audit.Id != request.AuditWorkId || workflow.Case.AuditReference is not { } reference
            || !AuditPolicy.CanUndo(
                Enum.Parse<CaseLifecycleState>(workflow.State),
                hasAudit: true,
                sentOrSending: workflow.ReportSentEvidenceId is not null || audit.ReportSentEvidenceId is not null
                    || await EfCaseReportSendHistoryQueries.SentOrSendingAsync(context, audit.Id, cancellationToken)))
        {
            throw new UndoAuditConflictException();
        }

        var primary = works.Single(item => item.Kind == CaseWorkKinds.Primary);
        var standing = await ReadPrimaryStandingAsync(context, caseId, audit.Id, cancellationToken);
        var primarySent = primary.ReportSentEvidenceId is not null
            || await context.CaseDeclaredReportSends.AnyAsync(
                mark => mark.WorkId == primary.Id && mark.UndoneAtUtc == null, cancellationToken);
        var restored = AuditPolicy.RestoredState(Enum.Parse<CaseLifecycleState>(standing.State), primarySent);
        // Without the Audit the primary report is the Case's only one again
        // and leaves nothing out.
        var primaryReport = await ChangePrimaryReportAsync(
            context, workflow, primary.Id, request, _ => ReportCourtParts.None, now, cancellationToken);
        var beforeVersion = workflow.Version;
        var beforeJson = JsonSerializer.Serialize(new
        {
            workflow.State, workflow.ReportApprovalId, workflow.ReportSentEvidenceId,
            AuditWorkId = audit.Id, AuditReference = reference
        });

        // Free the current slot and retire the generation, retaining all
        // evidence, filed artifacts and the Case's one folder owner.
        await EfCaseReportGenerationStore.MarkWorkStaleAsync(
            context, caseId, audit.Id, UndoEventKind, now, cancellationToken);
        audit.UndoneAtUtc = now;
        audit.ReportApprovalId = workflow.ReportApprovalId;
        workflow.Case.AuditReference = null;
        workflow.ReportApprovalId = primary.ReportApprovalId;
        workflow.ReportSentEvidenceId = primary.ReportSentEvidenceId;
        primary.ReportApprovalId = null;
        primary.ReportSentEvidenceId = null;
        if (workflow.State != restored.ToString())
        {
            workflow.State = restored.ToString();
            workflow.StateEnteredAtUtc = now;
        }

        await RestoreChaseAsync(context, workflow, restored, standing, now, cancellationToken);
        await VehicleRegistrationChanges.RecordUndoAsync(
            context, caseId, audit.Id, request.Actor, request.OperationKey, now, cancellationToken);
        var actor = await ActorNameAsync(context, request.Actor, cancellationToken);
        var issuedToken = CompleteWrite(workflow, request, primaryReport.Intent, now);
        var result = new UndoAuditResult(caseId, audit.Id, reference, restored, IsReplay: false)
        {
            Intent = primaryReport.Intent, IssuedSessionToken = issuedToken, CommittedVersion = workflow.Version
        };
        CaseMutationHistory.Add(
            context, workflow, request.Actor, request.OperationKey, request.Reason, UndoEventKind,
            fingerprint, beforeVersion, workflow.Version, beforeJson, JsonSerializer.Serialize(result),
            "undo-audit-v1", now, noteReason: AuditPolicy.UndoHistoryLine(reference, actor),
            resultJson: primaryReport.ResultJson(request.CallerRequestHash));

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Only a Not ready Case is chased, for the reason and at the time it was
    /// before Create audit. An Audit created before its history kept those is
    /// chased from now, as any Case entering Not ready is, for the reason its
    /// due work holds.
    /// </summary>
    private static async Task RestoreChaseAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, CaseLifecycleState restored,
        PrimaryStanding standing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (restored != CaseLifecycleState.NotReady)
        {
            CaseChaseState.Stop(workflow);
        }
        else if (workflow.DueWork is { } due && standing.DueState is { } dueState)
        {
            due.State = dueState;
            due.NextChaseAtUtc = standing.NextChaseAtUtc;
            due.HeldAtUtc = standing.HeldAtUtc;
            due.RemainingChaseIntervalTicks = standing.RemainingChaseIntervalTicks;
            due.MissingMaterialReason = standing.MissingMaterialReason ?? due.MissingMaterialReason;
            due.Version++;
        }
        else
        {
            var reason = workflow.DueWork?.MissingMaterialReason;
            // A chase scheduled while the Audit stood does not carry over.
            CaseChaseState.Stop(workflow);
            await CaseDueWorkScheduler.ScheduleAsync(
                context, workflow, workflow.DueWork?.DueBy, now, cancellationToken);
            workflow.DueWork!.MissingMaterialReason = reason ?? workflow.DueWork.MissingMaterialReason;
        }
    }

    private static async Task<PrimaryStanding> ReadPrimaryStandingAsync(
        PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken)
    {
        // Workflow versions order the creations even when the clock is fixed.
        var key = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.EventType == EventKind)
            .OrderByDescending(item => item.AfterVersion)
            .Select(item => item.OperationKey)
            .FirstAsync(cancellationToken);
        var history = await History(context, caseId, EventKind, key)
            .Select(row => new { row.BeforeJson, row.AfterJson }).SingleAsync(cancellationToken);
        if (JsonSerializer.Deserialize<CreatedWork>(history.AfterJson!)?.AuditWorkId != workId)
        {
            throw new UndoAuditConflictException();
        }
        return JsonSerializer.Deserialize<PrimaryStanding>(history.BeforeJson!)
            ?? throw new InvalidDataException("Missing primary work before Create audit.");
    }
}
