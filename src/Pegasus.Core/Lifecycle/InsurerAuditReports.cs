using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Lifecycle;

/// <summary>
/// What one recognised insurer (<see cref="ThirdPartyInsurers"/>) allows on an
/// Inspection that names it as the third party's, in a Claim Source's three
/// choices.
/// </summary>
public sealed record InsurerAuditReports(string Insurer, ClaimSourceAuditReports Setting, int Version);

public sealed record SaveInsurerAuditReportsRequest(
    string Insurer,
    ClaimSourceAuditReports Setting,
    int ExpectedVersion,
    ActionActor Actor,
    string OperationKey);

public interface IInsurerAuditReportsStore
{
    /// <summary>Every recognised insurer's setting, by name.</summary>
    Task<IReadOnlyList<InsurerAuditReports>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Saves one setting under the version it was read at. An unchanged one
    /// writes nothing. Throws <see cref="Workflow.WorkflowConfigurationVersionConflictException"/>
    /// when another save moved it on, and
    /// <see cref="Workflow.WorkflowConfigurationOperationConflictException"/> when the
    /// operation key was used for another change.
    /// </summary>
    Task<InsurerAuditReports> SaveAsync(SaveInsurerAuditReportsRequest request, CancellationToken cancellationToken);
}

public sealed class InsurerAuditReportsAdministration(IInsurerAuditReportsStore store)
{
    private readonly IInsurerAuditReportsStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<IReadOnlyList<InsurerAuditReports>> ListAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.ManageWorkflowConfiguration);
        return _store.ListAsync(cancellationToken);
    }

    public Task<InsurerAuditReports> SaveAsync(
        SaveInsurerAuditReportsRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.ManageWorkflowConfiguration);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        if (!ThirdPartyInsurers.Recognised.Contains(request.Insurer)
            || !Enum.IsDefined(request.Setting)
            || request.ExpectedVersion < 1)
        {
            throw new ArgumentException("A recognised insurer, its setting and its version are required.", nameof(request));
        }

        return _store.SaveAsync(request, cancellationToken);
    }
}
