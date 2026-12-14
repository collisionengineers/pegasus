using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

public sealed class CaseLastUpdateLabelsTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("manual_case_created", null, "Created")]
    [InlineData("case_held", "private reason", "On hold")]
    [InlineData("case_hold_released", null, "Hold released")]
    [InlineData("case_returned_to_review", null, "Returned to Review")]
    [InlineData("case_returned_to_engineer", null, "Returned to engineer")]
    [InlineData("case_reopened_NotReady", null, "Reopened")]
    [InlineData("case_reopened_Review", null, "Reopened")]
    [InlineData("case_reopened_ReportPreparation", null, "Reopened")]
    [InlineData("case_reopened_ReportSent", null, "Reopened")]
    [InlineData("garage_authorised", null, "Garage authorised")]
    [InlineData("garage_estimate_completed_requirements", null, "Moved to Review")]
    [InlineData("case_closed_PrincipalCancelled", null, "Closed")]
    [InlineData("state_ReportPreparation", "Assigned to andrew", "Assigned to andrew")]
    [InlineData("state_ReportPreparation", "Taken by andrew", "Assigned to andrew")]
    [InlineData("state_ReportPreparation", "Set to Unassigned", "Unassigned")]
    [InlineData("operator_note", "A note", "A note")]
    public void EligibleActAtTheStageInstantKeepsItsOwnWords(string type, string? reason, string expected)
    {
        var result = CaseLastUpdateLabels.Select(CaseLifecycleState.Review, At.AddDays(-1), At,
            new CaseLastUpdate(type, reason, At));
        Assert.Equal(expected, result?.Text);
        Assert.Equal(At, result?.AtUtc);
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, "Moved to Not ready")]
    [InlineData(CaseLifecycleState.Review, "Moved to Review")]
    [InlineData(CaseLifecycleState.ReportPreparation, "Moved to With Engineer")]
    [InlineData(CaseLifecycleState.Held, "On hold")]
    [InlineData(CaseLifecycleState.ReportSent, "Report sent")]
    [InlineData(CaseLifecycleState.PrincipalCancelled, "Closed")]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, "Closed")]
    [InlineData(CaseLifecycleState.CreatedInError, "Closed")]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked, "Closed")]
    public void NewerStageWinsOverAnOlderNote(CaseLifecycleState state, string expected)
    {
        var result = CaseLastUpdateLabels.Select(state, At.AddDays(-2), At,
            new CaseLastUpdate("operator_note", "Older note", At.AddMinutes(-1)));
        Assert.Equal(expected, result?.Text);
        Assert.Equal(At, result?.AtUtc);
    }

    [Fact]
    public void MissingStageTimeUsesCreationUnlessAnEligibleActExists()
    {
        var created = CaseLastUpdateLabels.Select(CaseLifecycleState.NotReady, At, null, null);
        Assert.Equal("Created", created?.Text);
        Assert.Equal(At, created?.AtUtc);
        var note = CaseLastUpdateLabels.Select(CaseLifecycleState.NotReady, At, null,
            new CaseLastUpdate("operator_note", "Staff note", At.AddMinutes(1)));
        Assert.Equal("Staff note", note?.Text);
        Assert.Equal(At.AddMinutes(1), note?.AtUtc);
    }

    [Fact]
    public void CreationAndOfficeYearUseTheOfficeCalendar()
    {
        Assert.Equal("Created", CaseLastUpdateLabels.Select(CaseLifecycleState.Review, At, At, null)?.Text);
        Assert.Equal("9 Dec", CaseLastUpdateLabels.Date(At, At));
        Assert.Equal("9 Dec 2026", CaseLastUpdateLabels.Date(At, At.AddYears(1)));
        var yearBoundary = new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal("31 Dec", CaseLastUpdateLabels.Date(yearBoundary, yearBoundary));
        var summerNight = new DateTimeOffset(2026, 6, 30, 23, 30, 0, TimeSpan.Zero);
        Assert.Equal("1 Jul", CaseLastUpdateLabels.Date(summerNight, summerNight));
    }
}
