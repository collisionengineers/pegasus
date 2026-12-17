using Pegasus.Core.Vehicle;
using Xunit;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class WorkMileagePolicyTests
{
    private static readonly DateTimeOffset First = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.Document)]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.Dashboard)]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.ExactMot)]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.ExactMot, MileageCandidateSource.Dashboard)]
    [InlineData(MileageCandidateSource.ExactMot, MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.ExactMot, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.PhotoLink, MileageCandidateSource.MotEstimate)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.Dashboard)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.Staff, MileageCandidateSource.OwnEstimate)]
    [InlineData(MileageCandidateSource.Document, MileageCandidateSource.OwnEstimate)]
    [InlineData(MileageCandidateSource.ExactMot, MileageCandidateSource.OwnEstimate)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCandidateSource.OwnEstimate)]
    [InlineData(MileageCandidateSource.PhotoLink, MileageCandidateSource.OwnEstimate)]
    [InlineData(MileageCandidateSource.MotEstimate, MileageCandidateSource.OwnEstimate)]
    public void ABetterSourceWinsRegardlessOfArrivalOrder(MileageCandidateSource higher, MileageCandidateSource lower)
    {
        var first = Candidate(higher, 10_000) with { Check = MileageCheckOutcome.Passed };
        var second = Candidate(lower, 20_000) with { Check = MileageCheckOutcome.Passed };
        var state = new WorkMileageState(null, false, false, "AA11AAA");

        Assert.Equal(first.Id, WorkMileagePolicy.Decide(state, [first, second], Agree).Standing?.Id);
        Assert.Equal(first.Id, WorkMileagePolicy.Decide(state, [second, first], Agree).Standing?.Id);
    }

    [Fact]
    public void AStaffClearIsNotRefilled()
    {
        var result = WorkMileagePolicy.Decide(
            new(null, true, false, "AA11AAA"), [Candidate(MileageCandidateSource.Document, 10_000)], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.StaffCleared, result.Reason);
    }

    [Fact]
    public void AReportSentKeepsTheExistingValue()
    {
        var current = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var result = WorkMileagePolicy.Decide(
            new(current, false, true, "AA11AAA"), [Candidate(MileageCandidateSource.Document, 20_000)], Agree);
        Assert.Equal(current.Id, result.Standing?.Id);
    }

    [Theory]
    [InlineData(MileageCandidateSource.Document)]
    [InlineData(MileageCandidateSource.Dashboard)]
    [InlineData(MileageCandidateSource.ExactMot)]
    [InlineData(MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.MotEstimate)]
    public void ASystemCandidateAfterTheReportIsSentCannotChangeTheWork(MileageCandidateSource source)
    {
        var current = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var incoming = Candidate(source, 20_000);
        var decision = WorkMileagePolicy.Decide(new(current, false, true, "AA11AAA"), [incoming], Agree);
        Assert.Equal(current.Id, decision.Standing?.Id);
        Assert.Equal(MileageDecisionReason.ReportSent, decision.Reason);
    }

    [Fact]
    public void StaffCanCorrectAfterTheReportIsSent()
    {
        var current = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var typed = Candidate(MileageCandidateSource.Staff, 20_000);
        var decision = WorkMileagePolicy.Decide(new(current, false, true, "AA11AAA", StaffAction: true), [typed], Agree);
        Assert.Equal(typed.Id, decision.Standing?.Id);
    }

    [Fact]
    public void ARegistrationChangeWithdrawsTheOldSystemValue()
    {
        var old = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var result = WorkMileagePolicy.Decide(new(old, false, false, "BB22BBB"), [], Agree);
        Assert.Null(result.Standing);
    }

    [Fact]
    public void AnUncheckedDashboardWaitsButAnUncheckedDocumentFills()
    {
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var document = Candidate(MileageCandidateSource.Document, 12_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var state = new WorkMileageState(null, false, false, "AA11AAA");
        Assert.Null(WorkMileagePolicy.Decide(state, [dashboard], Agree).Standing);
        Assert.Equal(document.Id, WorkMileagePolicy.Decide(state, [document], Agree).Standing?.Id);
    }

    [Fact]
    public void AnExplicitStaffValueCannotBeReplaced()
    {
        var staff = Candidate(MileageCandidateSource.Staff, 10_000);
        var result = WorkMileagePolicy.Decide(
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
        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [source], Agree);
        Assert.Null(result.Standing);
    }

    [Fact]
    public void AConflictingHigherDocumentHoldsTheExistingEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Fact]
    public void ARecheckedExactMotThatFailsDoesNotRemainAutomatically()
    {
        var exact = Candidate(MileageCandidateSource.ExactMot, 20000) with { Check = MileageCheckOutcome.Failed };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10000);
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [exact], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Fact]
    public void DashboardCanResolveAnEstimateSideWhenNothingCurrentlyStands()
    {
        var document = Candidate(MileageCandidateSource.Document, 20000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10000) with { Check = MileageCheckOutcome.Passed };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10000);
        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [document, dashboard, estimate], Agree);
        Assert.Equal(dashboard.Id, result.Standing?.Id);
    }

    [Fact]
    public void TwoFiguresThatBothFailDoNotResolveOneAnother()
    {
        var document = Candidate(MileageCandidateSource.Document, 20000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 20000) with { Check = MileageCheckOutcome.Failed };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 125000);
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document, dashboard], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Theory]
    [InlineData(MileageCheckOutcome.NotCheckedYet)]
    [InlineData(MileageCheckOutcome.CannotCheck)]
    public void UncheckedDocumentsStillUseDateOrder(MileageCheckOutcome check)
    {
        var earlier = Candidate(MileageCandidateSource.Document, 50000) with { Check = check };
        var later = Candidate(MileageCandidateSource.Document, 50050) with { Check = check, ObservedAt = First.AddDays(1) };
        Assert.Equal(later.Id, WorkMileagePolicy.Decide(new(earlier, false, false, "AA11AAA"), [later], PackageAgreement).Standing?.Id);
        var conflict = later with { Value = 55000, ObservedAt = First };
        Assert.Null(WorkMileagePolicy.Decide(new(earlier, false, false, "AA11AAA"), [conflict], PackageAgreement).Standing);
    }

    [Fact]
    public void WinnerKeepsItsSelectedReasonWhenLowerRankIsAlsoEvaluated()
    {
        var document = Candidate(MileageCandidateSource.Document, 50000);
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 49000);
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document, estimate], Agree);
        Assert.Equal(document.Id, result.Standing?.Id);
        Assert.Equal(MileageDecisionReason.Selected, result.Reason);
    }

    [Fact]
    public void WrongVehicleDocumentCannotCorroborateAnUncheckedDashboard()
    {
        var document = Candidate(MileageCandidateSource.Document, 50000) with { Registration = "BB22BBB" };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 50000) with { Check = MileageCheckOutcome.CannotCheck };
        Assert.Null(WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [document, dashboard], Agree).Standing);
    }

    [Fact]
    public void APhotoLinkCanFillBeforeTheLookupHasAnswered()
    {
        var photo = Candidate(MileageCandidateSource.PhotoLink, 20_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        Assert.Equal(photo.Id, WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
        Assert.Equal(photo.Id, WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
    }

    [Fact]
    public void APlateFreePhotoLinkCanStandAndAReportSentKeepsItAfterAFailedRecheck()
    {
        var photo = Candidate(MileageCandidateSource.PhotoLink, 50000) with { Registration = null };
        Assert.Equal(photo.Id, WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
        var failed = photo with { Check = MileageCheckOutcome.Failed };
        var decision = WorkMileagePolicy.Decide(new(failed, false, true, "AA11AAA"), [failed], Agree);
        Assert.Equal(photo.Id, decision.Standing?.Id);
        Assert.Equal(MileageDecisionReason.ReportSent, decision.Reason);
    }

    [Fact]
    public void AStaffUnitIsNotOverwrittenWithAnIncompatibleSystemPair()
    {
        var candidate = Candidate(MileageCandidateSource.Document, 50_000);
        var decision = WorkMileagePolicy.Decide(
            new(null, false, false, "AA11AAA", StaffUnit: VehicleMileageUnit.Kilometres), [candidate], Agree);
        Assert.Null(decision.Standing);
        Assert.Equal(MileageDecisionReason.StaffUnit, decision.Reason);
    }

    [Fact]
    public void FigureAndUnitRemainTheSelectedCandidatesPair()
    {
        var candidate = Candidate(MileageCandidateSource.Document, 50_000) with { Unit = VehicleMileageUnit.Kilometres };
        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [candidate], Agree);
        Assert.Equal(50_000, result.Standing?.Value);
        Assert.Equal(VehicleMileageUnit.Kilometres, result.Standing?.Unit);
    }

    [Fact]
    public void AnExactMotSharesTheDocumentRungAndOutranksPhotoSources()
    {
        var exact = Candidate(MileageCandidateSource.ExactMot, 50_000);
        var customer = Candidate(MileageCandidateSource.PhotoLink, 51_000);
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 52_000);
        Assert.Equal(exact.Id, WorkMileagePolicy.Decide(new(exact, false, false, "AA11AAA"), [customer, dashboard], Agree).Standing?.Id);
        var later = Candidate(MileageCandidateSource.Document, 50_000) with { ObservedAt = First.AddDays(1) };
        Assert.Equal(later.Id, WorkMileagePolicy.Decide(new(exact, false, false, "AA11AAA"), [later], Agree).Standing?.Id);
    }

    [Fact]
    public void ADocumentWithoutRegistrationMayFillButADifferentRegistrationMayNot()
    {
        var noRegistration = Candidate(MileageCandidateSource.Document, 50_000) with { Registration = null, ArrivedWithInstruction = true };
        var wrongRegistration = noRegistration with { Id = Guid.NewGuid(), Registration = "BB22BBB" };
        var state = new WorkMileageState(null, false, false, "AA11AAA");
        Assert.Equal(noRegistration.Id, WorkMileagePolicy.Decide(state, [noRegistration], Agree).Standing?.Id);
        Assert.Null(WorkMileagePolicy.Decide(state, [wrongRegistration], Agree).Standing);
        var formatted = noRegistration with { Id = Guid.NewGuid(), Registration = "AA11-AAA" };
        Assert.Equal(formatted.Id, WorkMileagePolicy.Decide(state, [formatted], Agree).Standing?.Id);
    }

    [Fact]
    public void ACorroboratingDashboardSettlesAFailedDocumentAgainstAnEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 20_000) with { Check = MileageCheckOutcome.Passed };
        var decision = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document, dashboard], Agree);
        Assert.Equal(document.Id, decision.Standing?.Id);
    }

    [Fact]
    public void ACorroboratingDashboardStandsWhenItAgreesWithTheEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var decision = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document, dashboard], Agree);
        Assert.Equal(dashboard.Id, decision.Standing?.Id);
    }

    [Fact]
    public void AnUncheckedDashboardCannotSettleAFailedDocumentAgainstAnEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.NotCheckedYet };
        var decision = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [document, dashboard, estimate], Agree);
        Assert.Null(decision.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, decision.Reason);
    }

    [Fact]
    public void APreviouslyStandingDocumentCanBeResolvedByADashboardOnTheEstimateSide()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var document = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var decision = WorkMileagePolicy.Decide(new(document, false, false, "AA11AAA"), [document, estimate, dashboard], Agree);
        Assert.Equal(dashboard.Id, decision.Standing?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PassedDocumentsOnDifferentDaysChooseTheLaterWhenThePackageAgrees(bool laterArrivedFirst)
    {
        var earlier = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed };
        var later = Candidate(MileageCandidateSource.Document, 10_050) with { Check = MileageCheckOutcome.Passed, ObservedAt = First.AddDays(1) };
        var standing = laterArrivedFirst ? later : earlier;
        var incoming = laterArrivedFirst ? earlier : later;
        var decision = WorkMileagePolicy.Decide(new(standing, false, false, "AA11AAA"), [incoming], PackageAgreement);
        Assert.Equal(later.Id, decision.Standing?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PassedDocumentsThatFailThePackagePairCheckHoldTheBoxEmpty(bool laterArrivedFirst)
    {
        var earlier = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed };
        var later = Candidate(MileageCandidateSource.Document, 5_000) with { Check = MileageCheckOutcome.Passed, ObservedAt = First.AddDays(1) };
        var standing = laterArrivedFirst ? later : earlier;
        var incoming = laterArrivedFirst ? earlier : later;
        var decision = WorkMileagePolicy.Decide(new(standing, false, false, "AA11AAA"), [incoming], PackageAgreement);
        Assert.Null(decision.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, decision.Reason);
    }

    [Fact]
    public void EquivalentSameDayReadingsInMilesAndKilometresKeepOneFigure()
    {
        var miles = Candidate(MileageCandidateSource.Document, 100_000) with { Check = MileageCheckOutcome.Passed };
        var kilometres = Candidate(MileageCandidateSource.Document, 160_934) with
        {
            Unit = VehicleMileageUnit.Kilometres, Check = MileageCheckOutcome.Passed, ObservedAt = First.AddHours(2)
        };
        var decision = WorkMileagePolicy.Decide(new(miles, false, false, "AA11AAA"), [kilometres], PackageAgreement);
        Assert.Equal(miles.Id, decision.Standing?.Id);
    }

    [Fact]
    public void SameDayReadingsThatFailThePairCheckConflict()
    {
        var first = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed };
        var second = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Passed };
        var decision = WorkMileagePolicy.Decide(new(first, false, false, "AA11AAA"), [second], PackageAgreement);
        Assert.Null(decision.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, decision.Reason);
    }

    [Fact]
    public void IdenticalDocumentFiguresKeepOneStandingFigure()
    {
        var first = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed };
        var second = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed, Id = Guid.NewGuid() };
        var decision = WorkMileagePolicy.Decide(new(first, false, false, "AA11AAA"), [second], PackageAgreement);
        Assert.Equal(first.Id, decision.Standing?.Id);
    }

    [Fact]
    public void AProtectedLegacyFigureSurvivesAFailedCheckButNotAHigherRankedArrival()
    {
        var old = Candidate(MileageCandidateSource.PhotoLink, 5_000) with { Check = MileageCheckOutcome.Failed };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 100_000);
        var state = new WorkMileageState(old, false, false, "AA11AAA", ProtectStandingFromCheck: true);
        var afterCheck = WorkMileagePolicy.Decide(state, [old, estimate], PackageAgreement);
        Assert.Equal(old.Id, afterCheck.Standing?.Id);
        var document = Candidate(MileageCandidateSource.Document, 100_000) with { Check = MileageCheckOutcome.Passed };
        var afterDocument = WorkMileagePolicy.Decide(state, [old, document], PackageAgreement);
        Assert.Equal(document.Id, afterDocument.Standing?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DashboardAgreementCannotDemoteAProtectedDocument(bool agreesWithFailedDocument)
    {
        var protectedDocument = Candidate(MileageCandidateSource.Document, 5_000);
        var failedDocument = Candidate(MileageCandidateSource.Document, 20_000) with { Check = MileageCheckOutcome.Failed };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 10_000);
        var dashboard = Candidate(MileageCandidateSource.Dashboard, agreesWithFailedDocument ? 20_000 : 10_000);
        var result = WorkMileagePolicy.Decide(
            new(protectedDocument, false, false, "AA11AAA", ProtectStandingFromCheck: true),
            [failedDocument, dashboard, estimate], Agree);
        Assert.Equal(protectedDocument.Id, result.Standing?.Id);
    }

    [Fact]
    public void OurOwnEstimateFillsAnEmptyMileage()
    {
        var own = Candidate(MileageCandidateSource.OwnEstimate, 36_194) with { Check = MileageCheckOutcome.Passed };

        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [own], Agree);

        Assert.Equal(own.Id, result.Standing?.Id);
    }

    [Theory]
    [InlineData(MileageCandidateSource.Document)]
    [InlineData(MileageCandidateSource.ExactMot)]
    [InlineData(MileageCandidateSource.PhotoLink)]
    [InlineData(MileageCandidateSource.MotEstimate)]
    public void AnySourceArrivingLaterReplacesOurOwnEstimate(MileageCandidateSource later)
    {
        var own = Candidate(MileageCandidateSource.OwnEstimate, 36_194) with { Check = MileageCheckOutcome.Passed };
        var arriving = Candidate(later, 36_500) with
        {
            Check = MileageCheckOutcome.Passed, ObservedAt = First.AddDays(1)
        };

        var result = WorkMileagePolicy.Decide(new(own, false, false, "AA11AAA"), [own, arriving], Agree);

        Assert.Equal(arriving.Id, result.Standing?.Id);
    }

    [Fact]
    public void OfTwoOfOurOwnEstimatesTheOneFiledFirstStands()
    {
        var earlier = Candidate(MileageCandidateSource.OwnEstimate, 24_000) with { Check = MileageCheckOutcome.Passed };
        var later = Candidate(MileageCandidateSource.OwnEstimate, 36_194) with
        {
            Check = MileageCheckOutcome.Passed, ObservedAt = First.AddDays(1)
        };

        Assert.Equal(earlier.Id, WorkMileagePolicy.Decide(
            new(later, false, false, "AA11AAA"), [later, earlier], Agree).Standing?.Id);
        Assert.Equal(earlier.Id, WorkMileagePolicy.Decide(
            new(earlier, false, false, "AA11AAA"), [earlier, later], Agree).Standing?.Id);
    }

    [Fact]
    public void OurOwnEstimateIsOfferedOnlyToAnEmptyMileage()
    {
        Assert.True(WorkMileagePolicy.MayDecideOnArrival(MileageCandidateSource.OwnEstimate, hasMileage: false));
        Assert.False(WorkMileagePolicy.MayDecideOnArrival(MileageCandidateSource.OwnEstimate, hasMileage: true));
        Assert.True(WorkMileagePolicy.MayDecideOnArrival(MileageCandidateSource.Document, hasMileage: true));
    }

    private static bool PackageAgreement(WorkMileageCandidate first, WorkMileageCandidate second) =>
        MotMileagePackage.Agrees(first, second, null);

    [Theory]
    [InlineData(MileageCandidateSource.Dashboard, MileageCheckOutcome.CannotCheck)]
    [InlineData(MileageCandidateSource.Dashboard, MileageCheckOutcome.NotCheckedYet)]
    [InlineData(MileageCandidateSource.UnlabelledPhoto, MileageCheckOutcome.CannotCheck)]
    [InlineData(MileageCandidateSource.UnlabelledPhoto, MileageCheckOutcome.NotCheckedYet)]
    public void PhotoWithoutPassingCheckNeverFillsEvenWhenDocumentAgrees(MileageCandidateSource source, MileageCheckOutcome check)
    {
        var photo = Candidate(source, 10_000) with { Check = check };
        var document = Candidate(MileageCandidateSource.Document, 10_000) with { Check = MileageCheckOutcome.Passed };
        Assert.Null(WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing);
        Assert.Null(WorkMileagePolicy.Decide(new(photo, false, false, "AA11AAA"), [photo], Agree).Standing);
        Assert.Equal(document.Id, WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo, document], Agree).Standing?.Id);
    }

    [Fact]
    public void UnlabelledPhotoFillsOnlyAfterPassingTheCheck()
    {
        var photo = Candidate(MileageCandidateSource.UnlabelledPhoto, 10_000) with { Check = MileageCheckOutcome.Passed };
        Assert.Equal(photo.Id, WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
    }

    [Fact]
    public void ARegistrationFreePhotoCannotFillWithoutACaseRegistration()
    {
        var photo = Candidate(MileageCandidateSource.UnlabelledPhoto, 10_000) with
        {
            Registration = null, Check = MileageCheckOutcome.Passed
        };
        Assert.Null(WorkMileagePolicy.Decide(new(null, false, false, null), [photo], Agree).Standing);
        Assert.Equal(photo.Id, WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [photo], Agree).Standing?.Id);
    }

    [Fact]
    public void AFailedPhotoCannotFillEvenWhenAnotherPhotoAgrees()
    {
        var failed = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Failed };
        var checkedPhoto = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        Assert.Equal(checkedPhoto.Id,
            WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [failed, checkedPhoto], Agree).Standing?.Id);
    }

    [Fact]
    public void AnUnlabelledPhotoThatFailsInBothUnitsDoesNotDisplaceTheEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 50_000);
        var photo = Candidate(MileageCandidateSource.UnlabelledPhoto, 5_000) with
        {
            Unit = null, Check = MileageCheckOutcome.Failed
        };
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [photo, estimate], Agree);
        Assert.Equal(estimate.Id, result.Standing?.Id);
    }

    [Theory]
    [InlineData(MileageCheckOutcome.Failed)]
    [InlineData(MileageCheckOutcome.CannotCheck)]
    [InlineData(MileageCheckOutcome.NotCheckedYet)]
    public void AnUnlabelledPhotoWithoutAPassingCheckDoesNotBlockALabelledDashboard(MileageCheckOutcome check)
    {
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var other = Candidate(MileageCandidateSource.UnlabelledPhoto, 50_000) with { Check = check, Unit = null };
        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [other, dashboard], Agree);
        Assert.Equal(dashboard.Id, result.Standing?.Id);
    }

    [Fact]
    public void AFailedLabelledDashboardStillConflictsWithTheEstimate()
    {
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 50_000);
        var dashboard = Candidate(MileageCandidateSource.Dashboard, 5_000) with { Check = MileageCheckOutcome.Failed };
        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [dashboard, estimate], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Fact]
    public void LabelledDashboardTakesPrecedenceOverAnUnlabelledPhoto()
    {
        var label = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var other = Candidate(MileageCandidateSource.UnlabelledPhoto, 11_000) with { Check = MileageCheckOutcome.Passed };
        Assert.Equal(label.Id, WorkMileagePolicy.Decide(new(other, false, false, "AA11AAA"), [other, label], Agree).Standing?.Id);
    }

    [Fact]
    public void DisagreeingPhotosOfTheSameKindCannotFill()
    {
        var first = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var second = Candidate(MileageCandidateSource.Dashboard, 12_000) with { Check = MileageCheckOutcome.Passed };
        var result = WorkMileagePolicy.Decide(new(first, false, false, "AA11AAA"), [first, second], Agree);
        Assert.Null(result.Standing);
        Assert.Equal(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    [Fact]
    public void AgreeingPhotosKeepOneStandingReading()
    {
        var first = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        var second = Candidate(MileageCandidateSource.Dashboard, 10_000) with { Check = MileageCheckOutcome.Passed };
        Assert.Equal(first.Id, WorkMileagePolicy.Decide(new(first, false, false, "AA11AAA"), [first, second], Agree).Standing?.Id);
    }

    [Fact]
    public void TheNewestLookupEstimateSupersedesTheEarlierEstimate()
    {
        var older = Candidate(MileageCandidateSource.MotEstimate, 50_000);
        var newer = Candidate(MileageCandidateSource.MotEstimate, 51_000) with { ObservedAt = First.AddDays(1) };
        Assert.Equal(newer.Id, WorkMileagePolicy.Decide(new(older, false, false, "AA11AAA"), [newer], Agree).Standing?.Id);
    }

    [Theory]
    [InlineData("null-miles-reread", null, VehicleMileageUnit.Miles, true, true)]
    [InlineData("miles-null-reread", VehicleMileageUnit.Miles, null, true, true)]
    [InlineData("null-km-reread", null, VehicleMileageUnit.Kilometres, true, false)]
    [InlineData("strict-null-miles", null, VehicleMileageUnit.Miles, false, false)]
    public void UnitComparisonKeepsStrictAndUnitlessMilesRulesDistinct(
        string scenario, VehicleMileageUnit? left, VehicleMileageUnit? right, bool unitlessIsMiles, bool expected)
    {
        _ = scenario;
        Assert.Equal(expected, WorkMileagePolicy.SameUnit(left, right, unitlessIsMiles));
    }

    [Fact]
    public void APickOnlyReadingNeverStands()
    {
        var kept = Candidate(MileageCandidateSource.Document, 48_000) with
        {
            Check = MileageCheckOutcome.Passed, PickOnly = true
        };

        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [kept], Agree);

        Assert.Null(result.Standing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APickOnlyStandingIsNeverAccepted(bool reportSent)
    {
        var kept = Candidate(MileageCandidateSource.Document, 48000) with { PickOnly = true };
        var result = WorkMileagePolicy.Decide(new(kept, false, reportSent, "AA11AAA"), [kept], Agree);
        Assert.Null(result.Standing);
    }

    [Fact]
    public void APickOnlyReadingDoesNotOutrankTheEstimate()
    {
        var kept = Candidate(MileageCandidateSource.Document, 48_000) with
        {
            Check = MileageCheckOutcome.Passed, PickOnly = true
        };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 50_000) with { Check = MileageCheckOutcome.Passed };

        var result = WorkMileagePolicy.Decide(new(null, false, false, "AA11AAA"), [kept, estimate], Agree);

        Assert.Equal(estimate.Id, result.Standing?.Id);
    }

    [Fact]
    public void AFailedPickOnlyReadingHoldsNothingBack()
    {
        var kept = Candidate(MileageCandidateSource.Document, 480_000) with
        {
            Check = MileageCheckOutcome.Failed, PickOnly = true
        };
        var estimate = Candidate(MileageCandidateSource.MotEstimate, 50_000) with { Check = MileageCheckOutcome.Passed };

        var result = WorkMileagePolicy.Decide(new(estimate, false, false, "AA11AAA"), [kept, estimate], Agree);

        Assert.Equal(estimate.Id, result.Standing?.Id);
        Assert.NotEqual(MileageDecisionReason.ConflictingReadings, result.Reason);
    }

    private static WorkMileageCandidate Candidate(MileageCandidateSource source, long value) =>
        new(Guid.NewGuid(), source, value, VehicleMileageUnit.Miles, First, "AA11AAA",
            MileageCandidateQualifier.Reading, MileageCheckOutcome.NotCheckedYet);

    private static bool Agree(WorkMileageCandidate first, WorkMileageCandidate second) => first.Value == second.Value;
}
