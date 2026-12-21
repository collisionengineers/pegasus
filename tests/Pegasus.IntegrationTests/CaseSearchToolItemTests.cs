using Pegasus.Core.Cases;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Mcp;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Case search tool's row for the two kinds of Case it can list: an ordinary Case carries its
/// lifecycle stage, and a Triage Case carries its real Triage state and no Case stage (Core's
/// positional stage on a Triage row is unused and reads as the first stage, NotReady).
/// </summary>
public sealed class CaseSearchToolItemTests
{
    private static readonly DateTimeOffset Now = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void AnOrdinaryCaseCarriesItsStageAndNoTriageState()
    {
        var row = CaseMcpTools.Map(Item(CaseType.Inspection, CaseLifecycleState.Held, triageState: null));

        Assert.Equal("Held", row.State);
        Assert.Null(row.TriageState);
        Assert.False(row.IsTriage);
    }

    [Theory]
    [InlineData(TriageState.Open, "Open")]
    [InlineData(TriageState.Cancelled, "Cancelled")]
    public void ATriageCaseCarriesItsTriageStateAndNoCaseStage(TriageState state, string expected)
    {
        var row = CaseMcpTools.Map(Item(CaseType.Triage, default, state));

        Assert.Null(row.State);
        Assert.Equal(expected, row.TriageState);
        Assert.True(row.IsTriage);
    }

    private static CaseSearchItem Item(CaseType type, CaseLifecycleState state, TriageState? triageState) => new(
        Guid.NewGuid(),
        type == CaseType.Triage ? "t.QDOS26001" : "QDOS26001",
        null,
        type,
        "QDOS",
        state,
        null,
        "AB12CDE",
        null,
        null,
        Now,
        "Email",
        Now)
    {
        TriageState = triageState,
    };
}
