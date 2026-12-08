using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

public sealed class GlassWaitingCopyTests
{
    [Fact]
    public void WaitingAndGiveUpCopyIsApproved()
    {
        Assert.DoesNotContain("TODO", CaseWorkspaceLabels.GlassSession.AwaitingGlassLabel, StringComparison.Ordinal);
        Assert.DoesNotContain("TODO", CaseWorkspaceLabels.GlassSession.AwaitingGlassNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("TODO", CaseWorkspaceLabels.GlassSession.GlassWaitExpiredNotice, StringComparison.Ordinal);
    }
}
