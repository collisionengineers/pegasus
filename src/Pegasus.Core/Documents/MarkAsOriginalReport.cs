using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Documents;

/// <summary>
/// Marks a filed document as an original report of its Case and keeps what it
/// printed. Any Case may have one, and more than one. The document is read
/// before the store's transaction opens; a document that cannot be read is
/// still marked, and its values stay hand-entered.
/// </summary>
public sealed class MarkAsOriginalReport(IMarkAsOriginalReportStore store, IReadOriginalReport originalReport)
{
    private readonly IMarkAsOriginalReportStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    private readonly IReadOriginalReport _originalReport =
        originalReport ?? throw new ArgumentNullException(nameof(originalReport));

    public async Task<OriginalReportRecorded> ExecuteAsync(
        MarkAsOriginalReportCommand command,
        CancellationToken cancellationToken = default)
    {
        OriginalReportPolicy.ValidateRequest(command);
        var read = await _originalReport.ForDocumentAsync(
            command.Actor,
            command.CaseId,
            command.DocumentOccurrenceId,
            command.DocumentVersionId,
            cancellationToken);
        return await _store.MarkAsOriginalReportAsync(command, read, cancellationToken);
    }
}

public static class OriginalReportPolicy
{
    /// <summary>
    /// <b>Original report missing</b>: an Audit of an original
    /// engineer's report with neither a filed original report nor
    /// standalone-Audit evidence kept at intake.
    /// </summary>
    public static bool IsMissing(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        Guid? standaloneAuditEvidenceId,
        bool hasCurrentAuditReport) =>
        ReadsTheDocuments(caseType, auditWorkflow, standaloneAuditEvidenceId)
        && !hasCurrentAuditReport;

    /// <summary>
    /// Whether <see cref="IsMissing"/> turns on the Case's filed documents: an
    /// Audit with no standalone-Audit evidence kept at intake. Any other Case
    /// is never missing its original report, so a caller that has not read its
    /// documents need not. A Garage authorisation and invoice Audit waits for
    /// no original report, though staff may mark one.
    /// </summary>
    public static bool ReadsTheDocuments(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        Guid? standaloneAuditEvidenceId) =>
        RecognisesReports(caseType, auditWorkflow, instructionPrincipal: null)
        && standaloneAuditEvidenceId is null;

    /// <summary>
    /// Recognise an original on an Audit of another firm's work and among the
    /// files that brought a PCH instruction. A PCH Inspection may have a report
    /// for reference without ever needing one for Review.
    /// </summary>
    public static bool RecognisesReports(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        string? instructionPrincipal) =>
        caseType == CaseType.Audit && auditWorkflow == AuditWorkflowKind.OriginalEngineerReport
        || caseType is (CaseType.Inspection or CaseType.InspectionAndAudit) && IntakeCaseCreation.IsPch(instructionPrincipal);

    /// <summary>
    /// The instruction's Principal is supplied only for the receipt the Case
    /// was created from. A later PCH document is still staff's to mark.
    /// </summary>
    public static bool AwaitsRecognition(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        CaseLifecycleState state,
        bool isArchived,
        Guid? standaloneAuditEvidenceId,
        bool hasCurrentAuditReport,
        string? instructionPrincipal = null) =>
        RecognisesReports(caseType, auditWorkflow, instructionPrincipal)
        && standaloneAuditEvidenceId is null && !hasCurrentAuditReport
        && !isArchived
        && !CaseLifecycleRules.IsTerminal(state);

    /// <summary>
    /// A retained file that may be the original report: the uploaded file
    /// itself or a message's attachment, never a photograph and never the
    /// message, whose instruction letter prints dates and references of its own.
    /// </summary>
    public static bool IsRecognitionCandidate(IntakeAssetRecord asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return (asset.Kind == IntakeAssetKind.Source && asset.Disposition == IntakeAssetDisposition.Source
                || asset.Kind == IntakeAssetKind.Attachment && asset.Disposition == IntakeAssetDisposition.Attachment)
            && !InstructionEvidenceImages.IsImage(asset.MediaType)
            && !EmailSourceFormat.IsMailMessage(asset.FileName, asset.MediaType);
    }

    public static void ValidateRequest(MarkAsOriginalReportCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        StaffAuthorization.Require(command.Actor, StaffAccessRight.PerformCasework);
        if (command.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(command));
        }
        if (command.DocumentOccurrenceId == Guid.Empty)
        {
            throw new ArgumentException("A document occurrence is required.", nameof(command));
        }
        if (command.DocumentVersionId == Guid.Empty)
        {
            throw new ArgumentException("A document version is required.", nameof(command));
        }
        if (command.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command),
                "The expected case version cannot be negative.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);
        if (command.OperationKey.Trim().Length > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command),
                "The operation key cannot exceed 100 characters.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(command.EditLeaseToken);
    }

    /// <summary>
    /// Whether the four Original report details of the Case's first marked
    /// report are the Case's own assessment fields: a standalone Audit's are,
    /// whichever workflow it follows. Every other marked report keeps its
    /// details with its figures.
    /// </summary>
    public static bool KeepsFirstReportsDetails(CaseType caseType) => caseType == CaseType.Audit;

    /// <summary>
    /// Whether the first marked report also gives the Case its mileage and its
    /// Inspection date: only on an Audit of an original engineer's report.
    /// </summary>
    public static bool GivesMileageAndInspectionDate(CaseType caseType, AuditWorkflowKind auditWorkflow) =>
        caseType == CaseType.Audit && auditWorkflow == AuditWorkflowKind.OriginalEngineerReport;

    /// <summary>Any open Case may have an original report marked, from any file but an image.</summary>
    public static void RequireEligible(CaseLifecycleState state, DocumentSemanticRole currentRole)
    {
        if (CaseLifecycleRules.IsTerminal(state))
        {
            throw new InvalidOperationException(
                "An original report can be recorded only for an open case.");
        }
        if (currentRole == DocumentSemanticRole.Image)
        {
            throw new InvalidOperationException(
                "An image cannot be marked as the original report.");
        }
    }
}
