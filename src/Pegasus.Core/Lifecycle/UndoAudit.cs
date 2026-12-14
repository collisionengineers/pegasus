using Pegasus.Core.Identity;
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
    Guid AuditWorkId)
    : CaseMutationRequest(CaseId, ExpectedVersion, Actor, OperationKey, Reason, EditLeaseToken);

public sealed record UndoAuditResult(
    Guid CaseId,
    Guid AuditWorkId,
    string AuditReference,
    CaseLifecycleState State,
    long Version,
    bool IsReplay);

public interface IUndoAuditStore
{
    Task<UndoAuditResult> UndoAsync(UndoAuditRequest request, CancellationToken cancellationToken);
}

/// <summary>A stale dialog or a send that won the race leaves the Case unchanged.</summary>
public sealed class UndoAuditConflictException() : InvalidOperationException("The Case changed. Reload it and retry.");

public sealed class UndoAudit(IUndoAuditStore store)
{
    private readonly IUndoAuditStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<UndoAuditResult> ExecuteAsync(UndoAuditRequest request, CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        if (request.AuditWorkId == Guid.Empty)
        {
            throw new UndoAuditConflictException();
        }

        return _store.UndoAsync(
            request with
            {
                OperationKey = request.OperationKey.Trim(),
                EditLeaseToken = request.EditLeaseToken.Trim(),
                Reason = request.Reason.Trim()
            },
            cancellationToken);
    }
}
