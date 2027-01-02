using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <param name="Version">The Case workflow version, or a Triage Case's Triage version, the filing is bound to.</param>
/// <param name="IsStaffDecision">Whether the association was a member of staff's decision rather than the pipeline's.</param>
internal sealed record PromotionTargetEvaluation(
    CaseFilingTargetDisposition Disposition,
    long Version = 0,
    bool IsStaffDecision = false,
    long AssociationVersion = 0);

/// <summary>
/// A receipt's filing plan on one Case that is not bound to an association
/// version, and the completion key paired with it.
/// </summary>
/// <param name="PlanKey">The plan's key: the one found, or the Case's own when none is.</param>
/// <param name="CompletionKey">The completion key that plan is finished under.</param>
/// <param name="Plan">The recorded plan, or null when none is recorded yet.</param>
internal sealed record OrdinaryPromotionPlan(
    string PlanKey,
    string CompletionKey,
    IntakeMutationHistoryEntity? Plan);

/// <summary>
/// Loads the facts <see cref="CaseFilingTargetRule"/> decides on: the plan
/// (<see cref="EfIntakeMutationStore"/>) and every custody step
/// (<see cref="Custody.EfCaseArtifactCustody"/>) read it here, so the two can
/// never disagree. An active association to the Case is required whoever made
/// it. A Triage Case answers through its Triage version.
/// </summary>
internal static class IntakePromotionTarget
{
    /// <summary>
    /// <see cref="CaseFilingTargetRule.AutomaticFilingStates"/> as stored,
    /// for a query that mirrors the rule in SQL.
    /// </summary>
    internal static readonly string[] AutomaticPromotionEligibleStates =
        CaseFilingTargetRule.AutomaticFilingStates
            .Select(state => state.ToString())
            .ToArray();

    public static async Task<PromotionTargetEvaluation> EvaluateAsync(
        PegasusDbContext db,
        Guid caseId,
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var association = await db.IntakeManualAssociations.AsNoTracking()
            .Where(item => item.IntakeReceiptId == receiptId && item.CaseId == caseId && item.IsActive)
            .Select(item => new { item.ActorKind, item.ActorSubjectId, item.Version })
            .SingleOrDefaultAsync(cancellationToken);
        if (association is null)
        {
            return new(CaseFilingTargetDisposition.NotApplicable);
        }

        var isStaffDecision = !string.Equals(
            association.ActorKind, nameof(ActorKind.SystemWorker), StringComparison.Ordinal);
        // Kept files following a record onto a Case file as a staff link does.
        var followsRecordMerge = !isStaffDecision
            && CaseFilingTargetRule.RecordLinkActors.Contains(association.ActorSubjectId, StringComparer.Ordinal);
        var caseRow = await db.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => new
            {
                item.OriginIntakeReceiptId,
                Workflow = db.CaseWorkflows
                    .Where(row => row.CaseId == caseId)
                    .Select(row => new
                    {
                        row.Version,
                        row.State,
                        row.ReportSentEvidenceId,
                        HasActiveDeclaredSend = db.CaseDeclaredReportSends.Any(declaration =>
                            declaration.UndoneAtUtc == null
                            && declaration.WorkId == (db.ActiveCaseWorks
                                .Where(work => work.CaseId == caseId && work.Kind == CaseWorkKinds.Audit)
                                .Select(work => (Guid?)work.Id)
                                .SingleOrDefault() ?? caseId))
                    })
                    .FirstOrDefault()
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (caseRow is null)
        {
            return new(CaseFilingTargetDisposition.NotApplicable);
        }

        var isOriginReceipt = caseRow.OriginIntakeReceiptId == receiptId;
        var workflow = caseRow.Workflow;
        // Only a member of staff's link, or one that follows a record's
        // merge, files material on a Triage Case, so only then is its Triage
        // version read.
        var triageVersion = workflow is null && (isStaffDecision || followsRecordMerge) && !isOriginReceipt
            ? await db.Triage.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => (long?)item.Version)
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        var facts = new CaseFilingTargetFacts(
            isStaffDecision,
            isOriginReceipt,
            workflow is null
                ? null
                : new(
                    Enum.TryParse<CaseLifecycleState>(workflow.State, out var state) ? state : null,
                    workflow.ReportSentEvidenceId is not null || workflow.HasActiveDeclaredSend),
            triageVersion is not null,
            followsRecordMerge);
        var disposition = CaseFilingTargetRule.Decide(facts);
        // Only a Case that no longer accepts the link asks whether the filing
        // had begun, so an ordinary filing reads nothing more.
        if (disposition == CaseFilingTargetDisposition.NotApplicable
            && workflow is not null
            && !isOriginReceipt
            && await HasOpenFilingAsync(db, caseId, receiptId, cancellationToken))
        {
            disposition = CaseFilingTargetRule.Decide(facts with { HasOpenFiling = true });
        }
        return new(disposition, workflow?.Version ?? triageVersion ?? 0, isStaffDecision, association.Version);
    }

    /// <summary>Whether the receipt's filing on this Case has a recorded plan and no completion.</summary>
    private static Task<bool> HasOpenFilingAsync(
        PegasusDbContext db,
        Guid caseId,
        Guid receiptId,
        CancellationToken cancellationToken) =>
        db.IntakeMutationHistory.AsNoTracking().AnyAsync(
            started => started.IntakeReceiptId == receiptId
                && started.CaseId == caseId
                && started.EventType == EfCaseFilingReplayStore.PromotionStartedEventType
                && !db.IntakeMutationHistory.Any(completed => completed.IntakeReceiptId == receiptId
                    && completed.CaseId == caseId
                    && completed.EventType == EfCaseFilingReplayStore.PromotionCompletedEventType),
            cancellationToken);

    /// <summary>
    /// The keys <see cref="SelectOrdinaryPlan"/> chooses among: the receipt's
    /// plan on this Case, then the one plan a build before #2656 recorded for
    /// the receipt whatever its Case.
    /// </summary>
    public static string[] OrdinaryPlanKeys(Guid receiptId, Guid caseId) =>
    [
        AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId),
        AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId)
    ];

    /// <summary>
    /// The plan a filing that is not bound to an association version resumes
    /// on this Case, from the history rows read under
    /// <see cref="OrdinaryPlanKeys"/>: the receipt's own plan on the Case;
    /// otherwise the receipt-wide plan an earlier build recorded, but only
    /// when it is this receipt's on this same Case; otherwise none, and a new
    /// plan is recorded under the Case's own key. Each plan is completed under
    /// its own paired key, so a plan made for another Case before a re-link
    /// never blocks or completes this Case's filing (#2656).
    /// </summary>
    public static OrdinaryPromotionPlan SelectOrdinaryPlan(
        IntakeMutationHistoryEntity[] rows,
        Guid receiptId,
        Guid caseId)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var caseKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId, caseId);
        var caseCompletion = AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, caseId);
        var casePlan = rows.SingleOrDefault(item => item.OperationKey == caseKey);
        if (casePlan is not null)
        {
            return new(caseKey, caseCompletion, casePlan);
        }

        var receiptKey = AutomaticCaseEvidencePromotionOperationKey.Plan(receiptId);
        var receiptPlan = rows.SingleOrDefault(item => item.OperationKey == receiptKey);
        if (receiptPlan is not null && receiptPlan.IntakeReceiptId == receiptId && receiptPlan.CaseId == caseId)
        {
            return new(
                receiptKey,
                AutomaticCaseEvidencePromotionOperationKey.Completion(receiptId, (long?)null),
                receiptPlan);
        }

        return new(caseKey, caseCompletion, null);
    }

    /// <summary>Reads the rows under <see cref="OrdinaryPlanKeys"/> and selects among them.</summary>
    public static async Task<OrdinaryPromotionPlan> FindOrdinaryPlanAsync(
        PegasusDbContext db,
        Guid receiptId,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var keys = OrdinaryPlanKeys(receiptId, caseId);
        var rows = await db.IntakeMutationHistory.AsNoTracking()
            .Where(item => keys.Contains(item.OperationKey))
            .ToArrayAsync(cancellationToken);
        return SelectOrdinaryPlan(rows, receiptId, caseId);
    }

    /// <summary>
    /// Whether the Case may receive the receipt's evidence now: the
    /// association and the Case's state are read again; an edit
    /// lease is not a reason to wait. The Case version is not
    /// read either: it only rises, so a sibling's filing never makes this one
    /// stale.
    /// </summary>
    public static async Task<bool> IsCurrentAsync(
        PegasusDbContext db,
        Guid caseId,
        Guid receiptId,
        CancellationToken cancellationToken,
        long? associationVersion = null)
    {
        var target = await EvaluateAsync(db, caseId, receiptId, cancellationToken);
        return target.Disposition == CaseFilingTargetDisposition.Current
            && (associationVersion is null || target.AssociationVersion == associationVersion);
    }
}
