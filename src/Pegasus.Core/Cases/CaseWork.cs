using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>
/// Which work of a Case its per-work data belongs to. Every Case has its
/// primary work. A further Audit drives the Case until it is undone.
/// </summary>
public enum CaseWorkKind
{
    Primary,
    Audit
}

/// <summary>
/// Which work a read or write addresses. <see cref="Current"/> (the default)
/// is the work the Case is on. <see cref="Primary"/> is the original
/// Inspection or Audit's own data.
/// </summary>
public enum CaseWorkSelector
{
    Current = 0,
    Primary = 1
}

public enum ReportSendChannel
{
    Email,
    WhatsApp
}

public sealed record DeclaredReportSend(
    Guid Id,
    Guid WorkId,
    ReportSendChannel Channel,
    Guid? MailboxId,
    string? MailboxAddress,
    DateTimeOffset MarkedAtUtc,
    string MarkedByKind,
    string MarkedBySubjectId,
    bool MarkedViaConnector,
    Guid CreditedEngineerId,
    Guid? GenerationId);

/// <summary>
/// One work of a Case. The primary work's id is the Case id. The primary work
/// keeps its report's approval and sent evidence once a further Audit
/// takes over the workflow.
/// </summary>
public sealed record CaseWork(
    Guid Id,
    Guid CaseId,
    CaseWorkKind Kind,
    DateTimeOffset CreatedAtUtc,
    ReportApprovalEvidence? ReportApproval = null,
    ApprovedMailboxReportSentEvidence? ReportSentEvidence = null,
    DeclaredReportSend? DeclaredReportSent = null);

/// <summary>The works of one Case: its primary work and, at most, one Audit work.</summary>
public sealed record CaseWorkSet(CaseWork Primary, CaseWork? Audit)
{
    public CaseWork Current => Audit ?? Primary;

    public bool HasAudit => Audit is not null;

    public CaseWork Select(CaseWorkSelector selector) =>
        selector == CaseWorkSelector.Primary ? Primary : Current;
}

public static class CaseWorkPolicy
{
    /// <summary>
    /// A report is an Audit report when it is made on a standalone Audit Case
    /// or from a further Audit on an Inspection.
    /// </summary>
    public static bool IsAuditReport(CaseType caseType, CaseWorkKind workKind) =>
        caseType == CaseType.Audit || workKind == CaseWorkKind.Audit;

    /// <summary>
    /// A report is a second Audit's when it is made from the Audit work of a
    /// standalone Audit Case: the report <see cref="CaseReferenceFormat.ReportReference"/>
    /// references <c>ap.{base}</c>. Its first Audit's report is the primary work's.
    /// </summary>
    public static bool IsSecondAuditReport(CaseType caseType, CaseWorkKind workKind) =>
        caseType == CaseType.Audit && workKind == CaseWorkKind.Audit;
}
