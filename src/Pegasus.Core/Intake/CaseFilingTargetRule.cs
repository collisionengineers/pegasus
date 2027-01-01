using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

public enum CaseFilingTargetDisposition
{
    /// <summary>No filing is due: the Case's own origin receipt, an automatic association the Case's state no longer accepts, or a Triage Case the pipeline associated.</summary>
    NotApplicable,

    /// <summary>The Case may receive the receipt's evidence now.</summary>
    Current
}

/// <param name="IsStaffAssociation">Whether the active association was a member of staff's decision rather than the pipeline's.</param>
/// <param name="IsOriginReceipt">Whether the receipt created the Case; acceptance custody filed its source.</param>
/// <param name="Workflow">The Case's workflow, or null for a Triage Case.</param>
/// <param name="HasTriage">Whether a Case with no workflow has its Triage record.</param>
/// <param name="FollowsRecordMerge">
/// Whether this association follows a record to its chosen Case. This
/// covers a photo link's kept files and an Unidentified WhatsApp burst.
/// </param>
/// <param name="HasOpenFiling">
/// Whether the receipt's filing on this Case has begun, with its plan
/// recorded, and has not completed.
/// </param>
public sealed record CaseFilingTargetFacts(
    bool IsStaffAssociation,
    bool IsOriginReceipt,
    CaseFilingWorkflowFacts? Workflow,
    bool HasTriage,
    bool FollowsRecordMerge = false,
    bool HasOpenFiling = false);

/// <param name="State">The workflow state, or null when the stored state is not one Pegasus knows.</param>
public sealed record CaseFilingWorkflowFacts(
    CaseLifecycleState? State,
    bool HasReportSentEvidence);

/// <summary>
/// The one rule for whether a receipt's retained evidence may be filed on the
/// Case it is actively associated with. A member of staff's association — a
/// staff link, or a destination declared on upload — files on any Case in any
/// state, including a Triage Case, which has no workflow. The
/// pipeline's own association begins to file only while the Case is in a state
/// automatic association accepts and no report has been sent
/// (<see cref="CaseAssociationEligibility.IsFormalCaseEligible"/>), and
/// never on a Triage Case, except where it follows a record's merge.
/// Those files follow the choice even on a Triage or report-sent Case. A
/// pipeline filing that began while the Case accepted it is finished whatever
/// state the Case has moved to, so a report sent between its plan and its
/// confirmation strands no file. No filing waits for
/// a Case edit lease, whoever holds it: it moves the Case version under the
/// lease like other system work.
/// </summary>
/// <remarks>
/// The plan, every custody step and the Case-filing replay listing all answer
/// through this rule; a store that filters on it in SQL mirrors it from
/// <see cref="AutomaticFilingStates"/>.
/// </remarks>
public static class CaseFilingTargetRule
{
    /// <summary>System links that follow a record to its declared Case.</summary>
    public static IReadOnlyList<string> RecordLinkActors { get; } =
        [PhotoCapture.PhotoCaptureIntakeRules.ReachActorId, WhatsApp.WhatsAppCaseAssociationPolicy.SystemActorId];

    /// <summary>The Case states the pipeline's own association files into while no report has been sent.</summary>
    public static IReadOnlyList<CaseLifecycleState> AutomaticFilingStates { get; } =
        Enum.GetValues<CaseLifecycleState>()
            .Where(state => CaseAssociationEligibility.IsFormalCaseEligible(state, false))
            .ToArray();

    public static CaseFilingTargetDisposition Decide(CaseFilingTargetFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.IsOriginReceipt)
        {
            return CaseFilingTargetDisposition.NotApplicable;
        }

        var filesInAnyState = facts.IsStaffAssociation || facts.FollowsRecordMerge;
        if (facts.Workflow is { } workflow)
        {
            if (!filesInAnyState
                && !facts.HasOpenFiling
                && !(workflow.State is { } state
                    && CaseAssociationEligibility.IsFormalCaseEligible(
                        state, workflow.HasReportSentEvidence)))
            {
                return CaseFilingTargetDisposition.NotApplicable;
            }

            return CaseFilingTargetDisposition.Current;
        }

        return filesInAnyState && facts.HasTriage
            ? CaseFilingTargetDisposition.Current
            : CaseFilingTargetDisposition.NotApplicable;
    }
}
