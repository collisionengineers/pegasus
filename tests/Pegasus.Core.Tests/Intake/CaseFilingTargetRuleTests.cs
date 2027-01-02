using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// Whether a receipt's retained evidence files on its associated Case now.
/// The rule has no edit-lease input: no filing waits for an editor; a member of staff's association files on any open Case, the
/// pipeline's begins only where automatic association is accepted, and one that began is finished.
/// </summary>
public sealed class CaseFilingTargetRuleTests
{
    [Theory]
    [InlineData(true, CaseLifecycleState.Review, CaseFilingTargetDisposition.Current)]
    [InlineData(true, CaseLifecycleState.ReportSent, CaseFilingTargetDisposition.Current)]
    [InlineData(false, CaseLifecycleState.Review, CaseFilingTargetDisposition.Current)]
    [InlineData(false, CaseLifecycleState.ReportSent, CaseFilingTargetDisposition.NotApplicable)]
    public void AStaffAssociationFilesInAnyStateAndThePipelinesOnlyWhereItIsAccepted(
        bool isStaffAssociation,
        CaseLifecycleState state,
        CaseFilingTargetDisposition expected)
    {
        Assert.Equal(expected, CaseFilingTargetRule.Decide(Facts(isStaffAssociation, state)));
    }

    /// <summary>
    /// A pipeline filing that began while the Case accepted it is finished
    /// whatever state the Case has moved to since (#3182). The Case's own
    /// origin receipt and a Triage Case stay out of the pipeline's reach.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.ReportSent)]
    [InlineData(CaseLifecycleState.PrincipalCancelled)]
    public void APipelineFilingThatBeganIsFinishedInAnyState(CaseLifecycleState state)
    {
        var begun = Facts(isStaffAssociation: false, state) with { HasOpenFiling = true };

        Assert.Equal(CaseFilingTargetDisposition.Current, CaseFilingTargetRule.Decide(begun));
        Assert.Equal(CaseFilingTargetDisposition.NotApplicable,
            CaseFilingTargetRule.Decide(begun with { IsOriginReceipt = true }));
        Assert.Equal(CaseFilingTargetDisposition.NotApplicable,
            CaseFilingTargetRule.Decide(begun with { Workflow = null, HasTriage = true }));
    }

    /// <summary>
    /// A photo link's kept paperwork and video, linked where its record
    /// merged, file wherever the photos went, as a member of staff's
    /// association does: a report-sent Case and a Triage Case included.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public void ALinkThatFollowsARecordsMergeFilesInAnyState(CaseLifecycleState state)
    {
        var facts = Facts(isStaffAssociation: false, state) with { FollowsRecordMerge = true };

        Assert.Equal(CaseFilingTargetDisposition.Current, CaseFilingTargetRule.Decide(facts));
    }

    [Theory]
    [InlineData(true, false, true, CaseFilingTargetDisposition.Current)]
    [InlineData(false, true, true, CaseFilingTargetDisposition.Current)]
    [InlineData(false, false, true, CaseFilingTargetDisposition.NotApplicable)]
    [InlineData(false, true, false, CaseFilingTargetDisposition.NotApplicable)]
    public void ATriageCaseTakesAStaffLinkOrOneThatFollowsARecordsMerge(
        bool isStaffAssociation,
        bool followsRecordMerge,
        bool hasTriage,
        CaseFilingTargetDisposition expected)
    {
        var facts = new CaseFilingTargetFacts(
            isStaffAssociation,
            IsOriginReceipt: false,
            Workflow: null,
            hasTriage,
            followsRecordMerge);

        Assert.Equal(expected, CaseFilingTargetRule.Decide(facts));
    }

    private static CaseFilingTargetFacts Facts(bool isStaffAssociation, CaseLifecycleState state) =>
        new(
            isStaffAssociation,
            IsOriginReceipt: false,
            new CaseFilingWorkflowFacts(
                state,
                HasReportSentEvidence: state == CaseLifecycleState.ReportSent),
            HasTriage: false);
}
