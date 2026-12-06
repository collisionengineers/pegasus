using Pegasus.Core.Vehicle;
using Xunit;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class WorkMileagePolicyTests
{
    private static readonly DateTimeOffset First = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.PhotoLink, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.Dashboard)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCandidateSource.PhotoLink)]
    public void ABetterSourceWinsRegardlessOfArrivalOrder(MileageCandidateSource higher, MileageCandidateSource lower)
    {
        var first = Candidate(higher, 10_000);
        var second = Candidate(lower, 20_000);
        var policy = new WorkMileagePolicy();
        var state = new WorkMileageState(null, false, false, "AA11AAA");

        Assert.Equal(first.Id, policy.Decide(state, [first, second], Agree).Standing?.Id);
        Assert.Equal(first.Id, policy.Decide(state, [second, first], Agree).Standing?.Id);
    }

    [Fact]
    public void AStaffClearIsNotRefilled()
    {
        var result = new WorkMileagePolicy().Decide(
            new(null, true, false, "AA11AAA"), [Candidate(MileageCandidateSource.Document, 10_000)], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.StaffCleared, result.Reason);
    }

    [Fact]
    public void AReportSentKeepsTheExistingValue()
    {
        var current = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var result = new WorkMileagePolicy().Decide(
            new(current, false, true, "AA11AAA"), [Candidate(MileageCandidateSource.Document, 20_000)], Agree);
        Assert.Equal(current.Id, result.Standing?.Id);
    }

    [Fact]
    public void ARegistrationChangeWithdrawsTheOldSystemValue()
    {
        var old = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var result = new WorkMileagePolicy().Decide(new(old, false, false, "BB22BBB"), [], Agree);
        Assert.Null(result.Standing);
    }

    [Fact]
    public void AnUncheckedDashboardWaitsButAnUncheckedDocumentFills()
    {
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var document = Candidate(MileageCandidateSource.Document, 12_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var policy = new WorkMileagePolicy();
        var state = new WorkMileageState(null, false, false, "AA11AAA");
        Assert.Null(policy.Decide(state, [dashboard], Agree).Standing);
        Assert.Equal(document.Id, policy.Decide(state, [document], Agree).Standing?.Id);
    }

    [Fact]
    public void AnExplicitStaffValueCannotBeReplaced()
    {
        var staff = Candidate(MileageCandidateSource.Staff, 10_000);
        var result = new WorkMileagePolicy().Decide(
            new(staff, false, false, "AA11AAA"), [Candidate(MileageCandidateSource.Document, 20_000)], Agree);
        Assert.Equal(staff.Id, result.Standing?.Id);
        Assert.Equal(MileageDecisionReason.StaffValue, result.Reason);
    }

    [Theory]
    [InlineData(MileageCandidateQualifier.Estimated)]
    [InlineData(MileageCandidateQualifier.Extrapolated)]
    [InlineData(MileageCandidateQualifier.Researched)]
    [InlineData(MileageCandidateQualifier.Zero)]
    [InlineData(MileageCandidateQualifier.Blank)]
    public void DocumentsThatDoNotStateAReadingAreNotSelected(MileageCandidateQualifier qualifier)
    {
        var source = Candidate(MileageCandidateSource.Document, 10_000) with { Qualifier = qualifier };
        var result = new WorkMileagePolicy().Decide(new(null, false, false, "AA11AAA"), [source], Agree);
        Assert.Null(result.Standing);
    }

    [Fact]
    public void AConflictingHigherDocumentHoldsTheExistingEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var result = new WorkMileagePolicy().Decide(new(estimate, false, false, "AA11AAA"), [document], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Fact]
    public void APhotoLinkCanFillBeforeTheLookupHasAnswered()
    {
        var photo = Candidate(MileageCandidateSource.PhotoLink, 20_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var policy = new WorkMileagePolicy();
        Assert.Equal(photo.Id, policy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
        Assert.Equal(photo.Id, policy.Decide(new(estimate, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
    }

    [Fact]
    public void FigureAndUnitRemainTheSelectedCandidatesPair()
    {
        var candidate = Candidate(MileageCandidateSource.Document, 50_000) with { Unit = VehicleMileageUnit.Kilometres };
        var result = new WorkMileagePolicy().Decide(new(null, false, false, "AA11AAA"), [candidate], Agree);
        Assert.Equal(50_000, result.Standing?.Value);
        Assert.Equal(VehicleMileageUnit.Kilometres, result.Standing?.Unit);
    }

    [Fact]
    public void AnExactMotStandsAboveTheCustomerPhotoLinkButBelowADashboard()
    {
        var exact = Candidate(MileageCandidateSource.ExactMot, 50_000);
        var customer = Candidate(MileageCandidateSource.PhotoLink, 51_000);
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 52_000);
        var policy = new WorkMileagePolicy();
        Assert.Equal(exact.Id, policy.Decide(new(exact, false, false, "AA11AAA"), [customer], Agree).Standing?.Id);
        Assert.Equal(dashboard.Id, policy.Decide(new(exact, false, false, "AA11AAA"), [dashboard], Agree).Standing?.Id);
    }

    [Fact]
    public void ADocumentWithoutRegistrationMayFillButADifferentRegistrationMayNot()
    {
        var noRegistration = Candidate(MileageCandidateSource.Document, 50_000) with { Registration = null, ArrivedWithInstruction = true };
        var wrongRegistration = noRegistration with { Id = Guid.NewGuid(), Registration = "BB22BBB" };
        var policy = new WorkMileagePolicy();
        var state = new WorkMileageState(null, false, false, "AA11AAA");
        Assert.Equal(noRegistration.Id, policy.Decide(state, [noRegistration], Agree).Standing?.Id);
        Assert.Null(policy.Decide(state, [wrongRegistration], Agree).Standing);
        var formatted = noRegistration with { Id = Guid.NewGuid(), Registration = "AA11 AAA" };
        Assert.Equal(formatted.Id, policy.Decide(state, [formatted], Agree).Standing?.Id);
    }

    [Fact]
    public void ACorroboratingDashboardSettlesAFailedDocumentAgainstAnEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 20_000);
        var decision = new WorkMileagePolicy().Decide(new(estimate, false, false, "AA11AAA"), [document, dashboard], Agree);
        Assert.Equal(document.Id, decision.Standing?.Id);
    }

    [Fact]
    public void TwoPassedDocumentsThatCannotBothBeRightHoldTheBoxEmpty()
    {
        var earlier = Candidate(MileageCandidateSource.Document, 10_000);
        var later = Candidate(MileageCandidateSource.Document, 20_000) with { ObservedAt = First.AddDays(1) };
        var decision = new WorkMileagePolicy().Decide(new(earlier, false, false, "AA11AAA"), [later], Agree);
        Assert.Null(decision.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, decision.Reason);
    }

    private static WorkMileageCandidate Candidate(MileageCandidateSource source, long value) =>
        new(Guid.NewGuid(), source, value, VehicleMileageUnit.Miles, First, "AA11AAA",
            MileageCandidateQualifier.Reading, MileageCheckOutcome.Passed);

    private static bool Agree(WorkMileageCandidate first, WorkMileageCandidate second) => first.Value == second.Value;
}
