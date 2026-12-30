using Pegasus.Core.Identity;

namespace Pegasus.Core.Workflow;

public enum CaseTransitionDestination
{
    Review,
    ReportPreparation
}

public sealed record TransitionCaseRequest(
    Guid CaseId,
    long ExpectedVersion,
    ActionActor Actor,
    string OperationKey,
    string Reason,
    string EditLeaseToken,
    CaseTransitionDestination Destination)
    : CaseMutationRequest(
        CaseId,
        ExpectedVersion,
        Actor,
        OperationKey,
        Reason,
        EditLeaseToken);

public interface IHoldCase
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        PutCaseOnHoldRequest request,
        CancellationToken cancellationToken);
}

public interface IReleaseCase
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        CaseMutationRequest request,
        CancellationToken cancellationToken);
}

public interface ITransitionCase
{
    Task<CaseWorkflowRecord> ExecuteAsync(
        TransitionCaseRequest request,
        CancellationToken cancellationToken);
}
