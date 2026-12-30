using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

/// <summary>
/// Cancellation messages (docs/product/cases.md): an open Case's Next action names the newest
/// linked message whose current classification is a cancellation; a closed
/// Case names none.
/// </summary>
public sealed class CaseCancellationNoticeTests
{
    private static readonly Guid CaseId = Guid.NewGuid();

    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public void AnOpenCaseCanShowACancellation(CaseLifecycleState state) =>
        Assert.True(CaseCancellationNotice.Applies(Workflow(state)));

    [Theory]
    [InlineData(CaseLifecycleState.PrincipalCancelled)]
    [InlineData(CaseLifecycleState.CreatedInError)]
    public void AClosedCaseShowsNoCancellation(CaseLifecycleState state) =>
        Assert.False(CaseCancellationNotice.Applies(Workflow(state)));

    private static CaseWorkflowRecord Workflow(CaseLifecycleState state) => new(
        CaseId, new(CaseId, "QDOS", 2026, 1, "QDOS260001"), state, null, null, null, null, null, null, null, 1);
}
