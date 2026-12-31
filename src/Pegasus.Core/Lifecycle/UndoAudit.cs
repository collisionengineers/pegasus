using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Lifecycle;

/// <summary>The work id distinguishes two successive Audits with the same reference.</summary>
public sealed record UndoAuditRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    Guid AuditWorkId,
    bool ContinuesSession = false,
    bool RendersReplacement = false,
    bool ConfirmsReplacement = false,
    Guid? ConfirmedReplacement = null)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken), IAuditWorkRequest;

public sealed record UndoAuditResult(
    Guid CaseId,
    Guid AuditWorkId,
    string AuditReference,
    CaseLifecycleState State,
    bool IsReplay) : AuditPrimaryReportResult(IsReplay);

public interface IUndoAuditStore
{
    Task<UndoAuditResult> UndoAsync(UndoAuditRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// What the connector call with this fingerprint committed, with the replacement documents
    /// recorded since, or null when none is recorded; a different request under the key is a conflict.
    /// </summary>
    Task<UndoAuditResult?> FindCallerReplayAsync(
        Guid caseId, string operationKey, string callerRequestHash, CancellationToken cancellationToken) =>
        Task.FromResult<UndoAuditResult?>(null);
}

/// <summary>A stale dialog or a send that won the race leaves the Case unchanged.</summary>
public sealed class UndoAuditConflictException() : InvalidOperationException("The Case changed. Reload it and retry.");

/// <summary>
/// Undoes the Case's Audit work. An unsent primary report that omitted court
/// parts because an Audit followed it is made again with them, as Create
/// audit makes its own replacement.
/// </summary>
public sealed class UndoAudit(IUndoAuditStore store, CaseReportActs reportActs)
{
    private readonly IUndoAuditStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly CaseReportActs _reportActs = reportActs ?? throw new ArgumentNullException(nameof(reportActs));

    /// <summary>What an identical connector call already completed, or null when none did.</summary>
    public async Task<UndoAuditResult?> FindReplayAsync(
        Guid caseId, string operationKey, ActionActor actor, string callerRequestHash, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var replayed = await _store.FindCallerReplayAsync(caseId, operationKey, callerRequestHash, cancellationToken);
        return replayed?.IsComplete == true ? replayed : null;
    }

    public async Task<UndoAuditResult> ExecuteAsync(UndoAuditRequest request, CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        if (request.AuditWorkId == Guid.Empty)
        {
            throw new UndoAuditConflictException();
        }

        var trimmed = request with
        {
            OperationKey = request.OperationKey.Trim(),
            EditLeaseToken = request.EditLeaseToken.Trim(),
            Reason = request.Reason.Trim()
        };
        var result = await _store.UndoAsync(trimmed, cancellationToken);
        return await AuditReplacementPress.RunAsync(
            _reportActs,
            trimmed,
            trimmed.EditLeaseToken,
            result,
            kind => AuditReplacementKeys.ForUndo(result.AuditWorkId, kind),
            async () => await _store.UndoAsync(trimmed, cancellationToken),
            cancellationToken) is { } press
                ? result with
                {
                    Observed = press.Observed,
                    ReplacementDocuments = press.Documents,
                    PressFailure = press.Failure
                }
                : result;
    }
}
