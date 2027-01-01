using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

internal sealed record ReportArtifactToolItem(
    Guid ArtifactId,
    string Kind,
    string Status,
    string Filing,
    string? FileName,
    string? MediaType,
    string? Sha256,
    long? ContentLength,
    Guid? DocumentId,
    Guid? DocumentVersionId,
    bool IsApproved);

internal sealed record ReportGenerationToolItem(
    Guid GenerationId,
    string WorkKind,
    string State,
    bool IsCurrent,
    bool IsStale,
    DateTimeOffset GeneratedAtUtc,
    long CaseVersion,
    long GenerationVersion,
    Guid? SupersededById,
    IReadOnlyList<ReportArtifactToolItem> Artifacts,
    [property: Description("Whether the generation is a Garage authorisation and invoice Audit's initial report: made once the garage is authorised and before the repairer's invoice, with no ULA Invoice.")]
    bool Initial);

internal sealed record ReportApprovalToolItem(
    Guid ApprovalId,
    string ArtifactIdentity,
    string ArtifactSha256,
    string ApprovedByKind,
    string ApprovedBy,
    DateTimeOffset ApprovedAtUtc);

internal sealed record ReportSentEvidenceToolItem(
    Guid EvidenceId,
    string MailboxIdentity,
    string InternetMessageIdentity,
    DateTimeOffset SentAtUtc,
    DateTimeOffset? LinkedAtUtc);

internal sealed record DeclaredReportSendToolItem(
    Guid DeclarationId,
    string Channel,
    DateTimeOffset MarkedAtUtc,
    string? MailboxAddress);

internal sealed record ReportSendingMailboxToolItem(Guid MailboxId, string Address);

internal sealed record MatchingReportSentEvidenceToolItem(
    Guid EvidenceId,
    Guid MailboxId,
    string MailboxAddress,
    string InternetMessageIdentity,
    DateTimeOffset SentAtUtc);

internal sealed record ReportListToolResult(
    Guid CaseId,
    string Work,
    long CaseVersion,
    string State,
    IReadOnlyList<ReportGenerationToolItem> Generations,
    ReportApprovalToolItem? Approval,
    ReportSentEvidenceToolItem? SentEvidence,
    IReadOnlyList<ReportSentEvidenceToolItem> AvailableSentEvidence,
    IReadOnlyList<ReportSendingMailboxToolItem> SendingMailboxes,
    IReadOnlyList<MatchingReportSentEvidenceToolItem> MatchingReportSentEvidence,
    DeclaredReportSendToolItem? DeclaredSend,
    string CorrelationId,
    bool? ReadyToGenerate,
    IReadOnlyList<ReportReadinessToolItem>? NotReadyReasons);

internal sealed record ReportReadinessToolItem(
    string Requirement,
    string Source,
    string WhyOutstanding,
    string HowToResolve);

internal sealed record ReportActionToolResult(
    Guid CaseId,
    string Action,
    string Outcome,
    long CaseVersion,
    string State,
    Guid? GenerationId,
    IReadOnlyList<ReportArtifactToolItem> Artifacts,
    IReadOnlyList<ReportReadinessToolItem> NotReadyReasons,
    string? FeeNoteOutcome,
    [property: Description("The Principal's own invoice (the ULA Invoice), made after the report for a Principal whose setting asks for it, on a Repairable or Contract repair outcome.")]
    string? PrincipalInvoiceOutcome,
    [property: Description("The images document, made after the report when the Principal's rules require it at send.")]
    string? ImagePackOutcome,
    [property: Description("The Repair Spec (the figure breakdown), made after the report when the Principal's rules require it at send.")]
    string? RepairSpecOutcome,
    string OperationKey,
    bool IsReplay = false);

/// <summary>
/// Automation Actor report tools: the Case's report
/// generations, and the acts staff take on them — Generate report (which makes
/// with the report the separate fee note, the Principal's own invoice for a
/// Principal whose setting asks for it, and the companions the
/// Principal's rules require), the Repair Spec and images companion
/// documents, recording report approval, and linking or unlinking retained
/// report-Sent evidence — through the same Core commands, lease and version
/// guards as the Case page. The operator approved report generation and
/// approval for the Automation Actor (7 October 2026). Nothing here sends:
/// sending is <c>pegasus_report_send</c>, under <c>automation.send</c>.
/// </summary>
[McpServerToolType]
internal sealed class ReportMcpTools(
    ICaseReportGenerationStore reportGenerations,
    ICaseReportSnapshotSource reportSnapshotSource,
    IGenerateCaseReport generateReport,
    IRecordCaseReportApproval recordApproval,
    ILinkReportEvidence linkEvidence,
    MarkReportSent markReportSent,
    IUnlinkReportEvidence unlinkEvidence,
    IGetCaseHeader getCaseHeader,
    IAvailableReportSentEvidenceQueries availableEvidence,
    ResolveCaseMailSender caseMailSenders,
    CaseReportActs reportActs,
    ICaseWorkflowQueries workflowQueries,
    FindCaseActionReplay findReplay,
    AutomationMcpAuditor auditor,
    Pegasus.Web.Presentation.OneCommandEdit leases)
{
    private const string UnlinkScopeDescription = "unlink_sent_evidence removes linked evidence from the current work; declarationId may name an active mark from the selected work.";

    private static readonly string[] Actions =
    [
        "generate_report", "generate_repair_spec", "generate_image_pack",
        "record_approval", "mark_report_sent", "link_sent_evidence", "unlink_sent_evidence",
    ];

    [McpServerTool(
        Name = "pegasus_report_list",
        Title = "List case reports",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists a Case's report generations for one work, as the Case page reads them: each generation's identifier, state (Pending, Confirmed or Stale), whether it is the work's current one, when it was generated and at which case version, whether it is a Garage authorisation and invoice Audit's initial report (initial), and its artifacts (AssessmentReport, FeeNote, PrincipalInvoice, RepairSpecification, ImagePack) with filing state, file name, SHA-256 and whether the recorded report approval names it. Also returns the work's recorded report approval, its linked report-Sent evidence, its active report-sent mark (channel and time), retained Sent evidence available to link (e-mails that carried a report of this work), sending mailboxes and all matching detected e-mails for the current report generation, which are returned only when that generation is not an initial report and its report is stored or storing. It returns readyToGenerate and notReadyReasons for the selected work, and generationVersion for each generation. Open its documents with pegasus_report_artifact_download.")]
    public async Task<ReportListToolResult> ListAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_report_list",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, workName) = await AutomationCaseWork.ReadWorkAsync(getCaseHeader, caseId, context.Actor, work, cancellationToken);
                var header = await getCaseHeader.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The case was not found.");
                var inputs = await reportSnapshotSource.GetAsync(caseId, context.Actor, selector, null, cancellationToken);
                var readiness = inputs is null || await reportActs.GetAccessAsync(context.Actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen
                    ? null
                    : CaseReportReadiness.Evaluate(inputs.Readiness);
                var (approval, sent) = WorkEvidence(header, selector);
                var generations = await reportGenerations.ListAsync(context.Actor, caseId, selector, cancellationToken);
                var current = generations.FirstOrDefault(generation => generation.SupersededById is null);
                var available = await availableEvidence.ListForWorkAsync(caseId, selector, cancellationToken);
                var markableGeneration = current is { IsInitial: false } && CaseReportDeliveryPolicy.IsDeliverable(current)
                    ? current
                    : null;
                var senders = markableGeneration is null
                    ? CaseMailSenderOptions.None
                    : await caseMailSenders.OptionsAsync(caseId, cancellationToken);
                IReadOnlyList<RetainedApprovedMailboxReportSentEvidence> matching = markableGeneration is null
                    ? []
                    : await availableEvidence.ListMatchingReportAsync(
                        caseId, selector, markableGeneration.Id, cancellationToken);
                var matchingToolItems = matching
                    .Select(evidence =>
                    {
                        var mailbox = senders.Mailboxes.SingleOrDefault(item =>
                            string.Equals(item.Address, evidence.MailboxIdentity, StringComparison.OrdinalIgnoreCase));
                        return mailbox is null
                            ? null
                            : new MatchingReportSentEvidenceToolItem(
                                evidence.EvidenceId,
                                mailbox.Id,
                                mailbox.Address,
                                evidence.InternetMessageIdentity,
                                evidence.SentAtUtc);
                    })
                    .OfType<MatchingReportSentEvidenceToolItem>()
                    .ToArray();
                return new ReportListToolResult(
                    caseId,
                    workName,
                    header.Workflow.Version,
                    header.Workflow.State.ToString(),
                    generations
                        .Select(generation => MapGeneration(generation, current?.Id, approval))
                        .ToArray(),
                    approval is null
                        ? null
                        : new ReportApprovalToolItem(
                            approval.ApprovalId,
                            approval.ArtifactIdentity,
                            approval.ArtifactSha256,
                            approval.ApprovedBy.Kind.ToString(),
                            approval.ApprovedBy.SubjectId,
                            approval.ApprovedAtUtc),
                    sent is null
                        ? null
                        : new ReportSentEvidenceToolItem(sent.EvidenceId, sent.MailboxIdentity, sent.InternetMessageIdentity,
                            sent.SentAtUtc, sent.LinkedAtUtc),
                    available
                        .Select(evidence => new ReportSentEvidenceToolItem(
                            evidence.EvidenceId,
                            evidence.MailboxIdentity,
                            evidence.InternetMessageIdentity,
                            evidence.SentAtUtc,
                            null))
                        .ToArray(),
                    [.. senders.Mailboxes.Select(mailbox => new ReportSendingMailboxToolItem(mailbox.Id, mailbox.Address))],
                    matchingToolItems,
                    WorkDeclaredSend(header, selector) is { } declared
                        ? new DeclaredReportSendToolItem(
                            declared.Id,
                            declared.Channel.ToString(),
                            declared.MarkedAtUtc,
                            declared.MailboxAddress)
                        : null,
                    context.TraceIdentifier,
                    readiness?.IsReady,
                    readiness?.Reasons.Select(reason => new ReportReadinessToolItem(
                        reason.Requirement, reason.Source, reason.WhyOutstanding, reason.HowToResolve)).ToArray());
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_report_action",
        Title = "Act on case report",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Takes one report act a member of staff takes on the Case page: generate_report (freezes the Case's accepted facts and renders the immutable report, filed to the Case; with it the separate fee note is made from the same generation, then the Principal's own invoice (the ULA Invoice), made after the report for a Principal whose setting asks for it, on a Repairable or Contract repair outcome, then the images document and the Repair Spec when the Principal's rules require them at send; a Garage authorisation and invoice Audit's initial report, made once the garage is authorised and before the repairer's invoice, makes no ULA Invoice), generate_repair_spec or generate_image_pack (a companion document of a current generation, whether or not its report's filing is confirmed yet; generationId defaulting to the work's current one), record_approval (records approval of one stored generated artifact, artifactId from pegasus_report_list; while the Case is With Engineer, or on the primary report of a Case that has its Audit; this is not a send), mark_report_sent (Mark the selected report sent by e-mail or WhatsApp. For e-mail, choose the sending mailbox. A matching detected e-mail links to the report. If several match, choose one by time sent. If none match, record the mark. Use the unlink action to remove a mark with a reason.), link_sent_evidence (links retained report-Sent evidence that carried a report of the selected work, evidenceId from pegasus_report_list; the current work's report moves the Case to Report sent) or unlink_sent_evidence (reason; the currently linked evidence unless evidenceId names it, or declarationId names the active mark). Nothing here sends a report; pegasus_report_send does. A generation that is not ready answers outcome NotReady with the reasons and records nothing. Needs the expected case version. A generation keeps the lease it runs under (one claimed for it alone is released afterwards); approval and the evidence acts are writes, which keep the lease they run under.")]
    public async Task<ReportActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description("Caller idempotency key prefixed 'mcp:'. The same call again answers from the record with isReplay true and renders nothing; a generation that stopped before all its documents were recorded runs again and needs its lease, or is refused once the generation is stale: generate again with a new key.")] string operationKey,
        [Description("The act: generate_report, generate_repair_spec, generate_image_pack, record_approval, mark_report_sent, link_sent_evidence or unlink_sent_evidence.")] string action,
        [Description(AutomationCaseWork.WorkDescription + " " + UnlinkScopeDescription)] string? work = null,
        [Description("generate_repair_spec and generate_image_pack: the current generation the companion document extends, whether or not its report's filing is confirmed yet; omit for the work's current generation.")] Guid? generationId = null,
        [Description("record_approval: the stored generated artifact approved (pegasus_report_list).")] Guid? artifactId = null,
        [Description("link_sent_evidence: the retained report-Sent evidence to link; unlink_sent_evidence: the linked evidence, defaulting to the one linked now.")] Guid? evidenceId = null,
        [Description("mark_report_sent: E-mail or WhatsApp.")] string? channel = null,
        [Description("mark_report_sent: the approved sending mailbox; required for E-mail.")] Guid? fromMailboxId = null,
        [Description("unlink_sent_evidence: the active declaration id from pegasus_report_list.")] Guid? declarationId = null,
        [Description("Why (case history reason, at most 500 characters). Required for record_approval, link_sent_evidence and unlink_sent_evidence.")] string? reason = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_report_action",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var verb = action?.Trim() ?? string.Empty;
                if (!Actions.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The action must be one of: " + string.Join(", ", Actions) + ".");
                }
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(getCaseHeader, caseId, context.Actor, work, cancellationToken);
                // Evidence unlink has no work of its own: refuse it before
                // the current evidence is read or a lease is taken. A declared
                // mark is addressed by its exact id from the selected work.
                if (verb == "unlink_sent_evidence" && declarationId is null && selector != CaseWorkSelector.Current)
                {
                    throw new McpException("unlink_sent_evidence acts on the current work only.");
                }
                var callerRequestHash = AutomationReplayHash.For("pegasus_report_action", context.Actor, new
                {
                    expectedVersion, action, work, generationId, artifactId, evidenceId, channel, fromMailboxId,
                    declarationId, reason
                });
                var result = verb switch
                {
                    "generate_report" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.AssessmentReport,
                        null, selector, callerRequestHash, editLeaseToken, cancellationToken),
                    "generate_repair_spec" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.RepairSpecification,
                        generationId, selector, callerRequestHash, editLeaseToken, cancellationToken),
                    "generate_image_pack" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.ImagePack,
                        generationId, selector, callerRequestHash, editLeaseToken, cancellationToken),
                    _ => await RecordAsync(
                        context, verb, caseId, expectedVersion, key, selector, artifactId, evidenceId,
                        verb == "mark_report_sent" ? string.Empty : RequireReason(verb, reason),
                        generationId, channel, fromMailboxId, declarationId,
                        callerRequestHash, editLeaseToken, cancellationToken),
                };
                var workflow = result.Workflow ?? await workflowQueries.GetAsync(caseId, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                return new ReportActionToolResult(
                    caseId,
                    verb,
                    result.Outcome,
                    workflow.Version,
                    workflow.State.ToString(),
                    result.Generation?.Id ?? result.GenerationId,
                    (result.Generation?.Artifacts ?? [])
                        .Select(artifact => MapArtifact(artifact, approvedSha256: null))
                        .ToArray(),
                    result.Reasons
                        .Select(item => new ReportReadinessToolItem(
                            item.Requirement, item.Source, item.WhyOutstanding, item.HowToResolve))
                        .ToArray(),
                    result.FeeNoteOutcome,
                    result.PrincipalInvoiceOutcome,
                    result.ImagePackOutcome,
                    result.RepairSpecOutcome,
                    key,
                    result.IsReplay);
            },
            cancellationToken);
    }

    /// <summary>
    /// One Generate, as the Case page's: the Case must be open in a state its
    /// assessment can be read in. generate_report is one press of Generate
    /// report (<see cref="CaseReportActs.GenerateReportAsync"/>): the report,
    /// its separate fee note, the Principal's own invoice and each companion
    /// the Principal's rules require, made together from the one frozen
    /// generation under the same lease. The call fails on the first document,
    /// in that order, that was not found or ended in a fault.
    /// </summary>
    private async Task<ActOutcome> GenerateAsync(
        AutomationActorContext context,
        Guid caseId,
        long expectedVersion,
        string key,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CaseWorkSelector selector,
        string callerRequestHash,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        var actor = context.Actor;
        var companionKeys = kind != CaseReportArtifactKind.AssessmentReport
            ? CaseReportCompanionKeys.None
            : new CaseReportCompanionKeys(
                OneCommandEditAuthority.DeriveOperationKey(key, ":fee-note"),
                OneCommandEditAuthority.DeriveOperationKey(key, ":principal-invoice"),
                OneCommandEditAuthority.DeriveOperationKey(key, ":image-pack"),
                OneCommandEditAuthority.DeriveOperationKey(key, ":repair-spec"));
        // The same call sent again while the first is still drawing waits for it
        // here, then reads the record, so each document is drawn once.
        await using var held = await reportGenerations.HoldCallAsync(caseId, key, cancellationToken);
        var made = await reportGenerations.FindCallerReplayAsync(actor, caseId, key, callerRequestHash, cancellationToken);
        if (made is not null
            && await reportActs.IsCompleteAsync(
                CaseReportActs.RequestFor(actor, caseId, expectedVersion, string.Empty, key, kind, targetGenerationId, selector),
                companionKeys, made, cancellationToken))
        {
            return new ActOutcome(
                RecordedOutcome(made, key)!, made, [],
                RecordedOutcome(made, companionKeys.FeeNote),
                RecordedOutcome(made, companionKeys.PrincipalInvoice),
                RecordedOutcome(made, companionKeys.ImagePack),
                RecordedOutcome(made, companionKeys.RepairSpec),
                IsReplay: true);
        }
        // No companion is made from a stale generation, so this press can never finish.
        if (made is { State: CaseReportGenerationState.Stale } && kind == CaseReportArtifactKind.AssessmentReport)
        {
            throw new McpException("The report generation is stale and not every document was made; generate the report again with a new operation key.");
        }
        if (await reportActs.GetAccessAsync(actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen)
        {
            throw new McpException("The case was not found or its report cannot be generated in its state.");
        }
        if (kind != CaseReportArtifactKind.AssessmentReport && targetGenerationId is null)
        {
            targetGenerationId = (await reportGenerations.GetCurrentAsync(actor, caseId, selector, cancellationToken))?.Id
                ?? throw new McpException("The work has no current report generation to extend; generate the report first.");
        }

        return await leases.RunCaseAsync(
            caseId,
            expectedVersion,
            editLeaseToken,
            actor,
            key,
            async token =>
            {
                var request = CaseReportActs.RequestFor(
                    actor, caseId, expectedVersion, token, key, kind, targetGenerationId, selector)
                    with { CallerRequestHash = callerRequestHash };
                if (kind != CaseReportArtifactKind.AssessmentReport)
                {
                    // One custody batch around the document's filing, as for a press.
                    await using var batch = generateReport.BeginBatch();
                    var single = Answered(new(request, await GenerateOneAsync(request, cancellationToken), null));
                    return new ActOutcome(
                        single.Outcome.ToString(), single.Generation, single.Reasons, null, null);
                }

                var documents = await reportActs.GenerateReportAsync(
                    request,
                    companionKeys,
                    cancellationToken);
                // Every document's outcome is read in the order they were made,
                // so the first not found or faulted fails the call.
                var report = Answered(documents[0]);
                string? feeNote = null;
                string? principalInvoice = null;
                string? imagePack = null;
                string? repairSpec = null;
                foreach (var document in documents.Skip(1))
                {
                    var outcome = Answered(document).Outcome.ToString();
                    switch (document.Request.Kind)
                    {
                        case CaseReportArtifactKind.FeeNote:
                            feeNote = outcome;
                            break;
                        case CaseReportArtifactKind.PrincipalInvoice:
                            principalInvoice = outcome;
                            break;
                        case CaseReportArtifactKind.ImagePack:
                            imagePack = outcome;
                            break;
                        default:
                            repairSpec = outcome;
                            break;
                    }
                }
                return new ActOutcome(
                    report.Outcome.ToString(), CaseReportActs.GenerationAfter(documents), report.Reasons,
                    feeNote, principalInvoice, imagePack, repairSpec);
            },
            cancellationToken);
    }

    /// <summary>
    /// How a document this call already made stands now, as the call that made it answers: Generated
    /// once Box confirms it, Pending on its way there. Null for one the call did not make.
    /// </summary>
    private static string? RecordedOutcome(CaseReportGenerationRecord generation, string? operationKey) =>
        generation.Artifacts.FirstOrDefault(artifact => artifact.OperationKey == operationKey) is { } artifact
            ? (artifact.Status == CaseReportArtifactStatus.Confirmed
                ? CaseReportGenerationOutcome.Generated
                : CaseReportGenerationOutcome.Pending).ToString()
            : null;

    private async Task<CaseReportGenerationResult> GenerateOneAsync(
        GenerateCaseReportRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await generateReport.ExecuteAsync(request, cancellationToken);
        }
        catch (ReportRenderRejectedException refusal)
        {
            // A render refusal says what stopped it, as the Case page shows it.
            throw new McpException(refusal.Message);
        }
    }

    /// <summary>
    /// One document's answer, or the fault that fails the call: a render
    /// refusal says what stopped it, as the Case page shows it; a document
    /// not found says so; any other fault goes on as it is.
    /// </summary>
    private static CaseReportGenerationResult Answered(CaseReportPressDocument document)
    {
        switch (document.Failure)
        {
            case ReportRenderRejectedException refusal:
                throw new McpException(refusal.Message);
            case { } failure:
                ExceptionDispatchInfo.Throw(failure);
                break;
        }
        var result = document.Result
            ?? throw new InvalidOperationException("A generated document answers its result.");
        return result.Outcome == CaseReportGenerationOutcome.NotFound
            ? throw new McpException("The case or report generation was not found.")
            : result;
    }

    private async Task<ActOutcome> RecordAsync(
        AutomationActorContext context,
        string verb,
        Guid caseId,
        long expectedVersion,
        string key,
        CaseWorkSelector selector,
        Guid? artifactId,
        Guid? evidenceId,
        string reason,
        Guid? generationId,
        string? channel,
        Guid? fromMailboxId,
        Guid? declarationId,
        string callerRequestHash,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        var actor = context.Actor;
        switch (verb)
        {
            case "record_approval" when artifactId.GetValueOrDefault() == Guid.Empty:
                throw new McpException("The record_approval action needs artifactId.");
            case "link_sent_evidence" when evidenceId.GetValueOrDefault() == Guid.Empty:
                throw new McpException("The link_sent_evidence action needs evidenceId.");
            case "unlink_sent_evidence" when declarationId == Guid.Empty:
                throw new McpException("This report has no active mark to remove.");
        }

        // A repeat is answered before the act's subject is read: a recorded
        // act may have changed what the Case holds, and an Audit created since
        // an approval leaves its report on the first work.
        if (verb != "mark_report_sent"
            && await findReplay.ExecuteAsync(caseId, key, actor, callerRequestHash, verb, null, cancellationToken))
        {
            return new ActOutcome(
                "Recorded",
                verb == "record_approval"
                    ? await ApprovedAsync(actor, caseId, selector, artifactId!.Value, cancellationToken)
                        ?? await ApprovedAsync(actor, caseId, CaseWorkSelector.Primary, artifactId.Value, cancellationToken)
                    : null,
                [],
                null,
                null,
                IsReplay: true);
        }

        ReportApprovalSubmission? submission = null;
        CaseReportGenerationRecord? approved = null;
        CaseReportGenerationRecord? markedGeneration = null;
        var markedGenerationId = Guid.Empty;
        Guid evidence = Guid.Empty;
        Pegasus.Core.Cases.ReportSendChannel? markChannel = null;
        switch (verb)
        {
            case "record_approval":
                var id = artifactId!.Value;
                approved = await ApprovedAsync(actor, caseId, selector, id, cancellationToken)
                    ?? throw new McpException("The artifact is not a report artifact of this work.");
                var artifact = approved.Artifacts.Single(item => item.Id == id);
                if (!CaseReportDeliveryPolicy.IsDeliverable(artifact) || string.IsNullOrWhiteSpace(artifact.Sha256))
                {
                    throw new McpException("Only a stored generated artifact can be approved.");
                }
                // The approval identity is derived from the call, so a replay
                // of the same operation key records the same approval once.
                submission = new(ApprovalId(caseId, key), artifact.Id.ToString("D"), artifact.Sha256);
                break;
            case "link_sent_evidence":
                evidence = evidenceId!.Value;
                break;
            case "mark_report_sent":
                if (generationId == Guid.Empty)
                {
                    throw new McpException("Generate and confirm the report before marking it sent.");
                }
                markChannel = channel?.Trim() switch
                {
                    "E-mail" or "Email" => Pegasus.Core.Cases.ReportSendChannel.Email,
                    "WhatsApp" => Pegasus.Core.Cases.ReportSendChannel.WhatsApp,
                    _ => throw new McpException("Choose E-mail or WhatsApp.")
                };
                break;
            default:
                if (declarationId is null)
                {
                    evidence = evidenceId is { } named && named != Guid.Empty
                        ? named
                        : (await workflowQueries.GetAsync(caseId, cancellationToken))?.ReportSentEvidence?.EvidenceId
                            ?? throw new McpException("The case has no linked report-Sent evidence to unlink.");
                }
                break;
        }

        // Linking also returns the tasks Report sent created; the tool reads the workflow alone.
        async Task<CaseWorkflowRecord> LinkAsync(LinkReportEvidenceRequest request) =>
            (await linkEvidence.ExecuteAsync(request, cancellationToken)).Workflow;

        if (verb == "mark_report_sent")
        {
            var replay = await markReportSent.FindReplayAsync(
                new MarkReportSentRequest(
                    caseId,
                    expectedVersion,
                    actor,
                    key,
                    string.Empty,
                    editLeaseToken ?? string.Empty,
                    selector,
                    generationId ?? Guid.Empty,
                    markChannel!.Value,
                    fromMailboxId,
                    evidenceId),
                cancellationToken);
            if (replay is not null)
            {
                markedGenerationId = replay.GenerationId;
                return new ActOutcome(
                    "Recorded",
                    null,
                    [],
                    null,
                    null,
                    Workflow: replay.Workflow,
                    GenerationId: markedGenerationId,
                    IsReplay: true);
            }

            markedGeneration = generationId is { } selectedGenerationId
                ? await reportGenerations.GetAsync(actor, caseId, selectedGenerationId, cancellationToken)
                    ?? throw new McpException("Generate and confirm the report before marking it sent.")
                : await reportGenerations.GetCurrentAsync(actor, caseId, selector, cancellationToken)
                    ?? throw new McpException("Generate and confirm the report before marking it sent.");
            markedGenerationId = markedGeneration.Id;
        }

        var workflow = await leases.RunCaseAsync(
            caseId,
            expectedVersion,
            editLeaseToken,
            actor,
            key,
            token => verb switch
            {
                "record_approval" => recordApproval.ExecuteAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, submission!, selector) { CallerRequestHash = callerRequestHash },
                    cancellationToken),
                "mark_report_sent" => MarkAsync(token),
                "link_sent_evidence" => LinkAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, evidence, selector) { CallerRequestHash = callerRequestHash }),
                _ => unlinkEvidence.ExecuteAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, evidence, declarationId, selector) { CallerRequestHash = callerRequestHash },
                    cancellationToken),
            },
            cancellationToken);
        return new ActOutcome(
            "Recorded",
            verb == "mark_report_sent" ? null : approved ?? markedGeneration,
            [],
            null,
            null,
            Workflow: verb == "mark_report_sent" ? workflow : null,
            GenerationId: verb == "mark_report_sent" ? markedGenerationId : null);

        async Task<CaseWorkflowRecord> MarkAsync(string token)
        {
            return (await markReportSent.ExecuteAsync(
                new MarkReportSentRequest(
                    caseId,
                    expectedVersion,
                    actor,
                    key,
                    string.Empty,
                    token,
                    selector,
                    markedGenerationId,
                    markChannel!.Value,
                    fromMailboxId,
                    evidenceId),
                cancellationToken)).Workflow;
        }
    }

    /// <summary>The work's generation that holds the artifact an approval names, or null.</summary>
    private async Task<CaseReportGenerationRecord?> ApprovedAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector selector, Guid artifactId, CancellationToken cancellationToken) =>
        (await reportGenerations.ListAsync(actor, caseId, selector, cancellationToken))
            .FirstOrDefault(generation => generation.Artifacts.Any(item => item.Id == artifactId));

    private static string RequireReason(string verb, string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? throw new McpException($"The {verb} action needs a reason.")
            : reason;

    /// <summary>
    /// The selected work's recorded approval and linked Sent evidence. The
    /// Case's current work keeps them on the Case's workflow; only the
    /// Inspection work of a Case that has its Audit, a past work, keeps its
    /// own, as the workflow store records them.
    /// </summary>
    private static (ReportApprovalEvidence? Approval, ApprovedMailboxReportSentEvidence? Sent) WorkEvidence(
        CaseHeader header,
        CaseWorkSelector selector) =>
        selector == CaseWorkSelector.Primary && header.Works is { HasAudit: true } works
            ? (works.Primary.ReportApproval, works.Primary.ReportSentEvidence)
            : (header.Workflow.ReportApproval, header.Workflow.ReportSentEvidence);

    private static DeclaredReportSend? WorkDeclaredSend(CaseHeader header, CaseWorkSelector selector) =>
        selector == CaseWorkSelector.Primary && header.Works is { HasAudit: true } works
            ? works.Primary.DeclaredReportSent
            : header.Works?.Current.DeclaredReportSent;

    private static ReportGenerationToolItem MapGeneration(
        CaseReportGenerationRecord generation,
        Guid? currentId,
        ReportApprovalEvidence? approval) => new(
        generation.Id,
        generation.WorkKind.ToString(),
        generation.State.ToString(),
        generation.Id == currentId,
        generation.State == CaseReportGenerationState.Stale || generation.SupersededById is not null,
        generation.GeneratedAtUtc,
        generation.CaseVersion,
        generation.Version,
        generation.SupersededById,
        generation.Artifacts.Select(artifact => MapArtifact(artifact, approval?.ArtifactSha256)).ToArray(),
        generation.IsInitial);

    private static ReportArtifactToolItem MapArtifact(CaseReportArtifactRecord artifact, string? approvedSha256) => new(
        artifact.Id,
        artifact.Kind.ToString(),
        artifact.Status.ToString(),
        artifact.Filing.ToString(),
        artifact.FileName,
        artifact.MediaType,
        artifact.Sha256,
        artifact.ContentLength,
        artifact.DocumentId,
        artifact.VersionId,
        approvedSha256 is not null
            && artifact.Sha256 is not null
            && string.Equals(artifact.Sha256, approvedSha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>A stable approval identity for one Case and operation key.</summary>
    private static Guid ApprovalId(Guid caseId, string operationKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"report-approval:{caseId:D}:{operationKey}")).AsSpan(0, 16));

    /// <summary>One act's outcome before the Case's new version is read back.</summary>
    private sealed record ActOutcome(
        string Outcome,
        CaseReportGenerationRecord? Generation,
        IReadOnlyList<AssessmentReadinessItem> Reasons,
        string? FeeNoteOutcome,
        string? PrincipalInvoiceOutcome,
        string? ImagePackOutcome = null,
        string? RepairSpecOutcome = null,
        CaseWorkflowRecord? Workflow = null,
        Guid? GenerationId = null,
        bool IsReplay = false);
}
