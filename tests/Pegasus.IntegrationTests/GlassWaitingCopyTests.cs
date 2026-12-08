using Pegasus.Core.Assessment;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

public sealed class GlassWaitingCopyTests
{
    [Fact]
    public void WaitingShowsTheOperatorsWords()
    {
        Assert.Equal("Waiting for Glass's", CaseWorkspaceLabels.GlassSession.StateLabel(GlassRepairEstimateSessionState.AwaitingGlass));
        Assert.Equal("Glass's has not sent the estimate yet. Pegasus tries again every 5 minutes for 2 hours.",
            CaseWorkspaceLabels.GlassSession.OutcomeMessage(GlassRepairEstimateSessionState.AwaitingGlass));
    }
}
