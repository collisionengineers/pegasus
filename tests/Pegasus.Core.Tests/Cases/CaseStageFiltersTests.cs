using Pegasus.Core.Cases;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Cases;

public sealed class CaseStageFiltersTests
{
    [Fact]
    public void TheStagesAreOnePerStageWordInWorkflowOrder()
    {
        string[] expected = ["NotReady", "Review", "ReportPreparation", "ReportSent", "Query", "Held", "Closed"];
        Assert.Equal(expected, CaseStageFilters.Options.Select(option => option.Key));
    }

    [Fact]
    public void ReportSentIsACaseWithNoOpenQueryQueryIsAnyOpenCaseWithOneAndClosedIsEveryClosedDisposition()
    {
        var reportSent = CaseStageFilters.Find("ReportSent")!;
        CaseLifecycleState[] reportSentStates = [CaseLifecycleState.ReportSent];
        Assert.Equal(reportSentStates, reportSent.States);
        Assert.False(reportSent.HasOpenQuery);

        var query = CaseStageFilters.Find(CaseStageFilters.QueryKey)!;
        Assert.True(query.HasOpenQuery);
        Assert.Equal(
            Enum.GetValues<CaseLifecycleState>().Where(state => !CaseLifecycleRules.IsTerminal(state)),
            query.States);

        var closed = CaseStageFilters.Find(CaseStageFilters.ClosedKey)!;
        Assert.Null(closed.HasOpenQuery);
        Assert.Equal(
            Enum.GetValues<CaseLifecycleState>().Where(CaseLifecycleRules.IsTerminal),
            closed.States);
    }

    [Theory]
    [InlineData("review", "Review")]
    [InlineData("  Held ", "Held")]
    [InlineData("QUERY", "Query")]
    public void AStageIsFoundByItsNameInAnyCaseAndTrimmed(string value, string key) =>
        Assert.Equal(key, CaseStageFilters.Find(value)!.Key);

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("0")]
    [InlineData("Nonsense")]
    [InlineData("Review, Held")]
    public void ANameThatIsNoStageFindsNone(string? value) =>
        Assert.Null(CaseStageFilters.Find(value));
}
