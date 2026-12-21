using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record SendMailboxToolItem(
    [property: Description("The Outgoing approved mailbox. Its address is what pegasus_report_send and pegasus_mail_send take as fromMailbox, except for forward, which takes none.")] Guid MailboxId,
    string Address,
    [property: Description("Whether it is the default the send leaves from when none is named.")] bool IsDefault);

internal sealed record SendRecipientToolItem(
    string Address,
    [property: Description("Where the address comes from, as the Send report dialogue names it; null for a reply's own recipients.")] string? Source);

internal sealed record SendAttachmentToolItem(
    [property: Description("What pegasus_mail_send's attachments takes: a Case document's versionId, or for triage_reply the intake asset id. A report's files are in report.offeredFiles.")] Guid? SourceId,
    string FileName,
    string MediaType,
    long ContentLength);

internal sealed record SendDocumentToolItem(
    [property: Description("AssessmentReport is always sent; FeeNote, PrincipalInvoice, RepairSpecification or ImagePack are the companions pegasus_report_send's attach takes.")] string Kind,
    [property: Description("Stored, BeingStored, NotProduced, StorageFailed or Unconfirmed.")] string Filing,
    string? FileName,
    [property: Description("Whether this document can be sent: Stored, or BeingStored with its digest.")] bool Sendable);

internal sealed record SendOfferedFileToolItem(
    [property: Description("The Case file's occurrence: the caseDocumentIds pegasus_report_send takes.")] Guid OccurrenceId,
    [property: Description("The file's type, such as CeEstimate, ExternalEstimate or RepairInvoice.")] string Type,
    string FileName,
    [property: Description("Whether the dialogue offers it ticked.")] bool Ticked);

internal sealed record SendFiledEstimateToolItem(
    [property: Description("The filed estimate's occurrence on the Case.")] Guid OccurrenceId,
    string FileName,
    [property: Description("The format it was read in, such as Audatex.")] string? Provider);

internal sealed record SendRemovalToolItem(
    string Address,
    [property: Description("Why the Principal's sending rules keep the address out of the send.")] string Reason);

internal sealed record SendReportPreparationToolResult(
    [property: Description("current, inspection or primary: the work whose report is sent.")] string Work,
    Guid GenerationId,
    [property: Description("The generation's version, as pegasus_report_send's expectedGenerationVersion takes it.")] long GenerationVersion,
    [property: Description("Whether the generation is an initial report, whose send offers the Case's CE estimates ticked.")] bool InitialReport,
    [property: Description("Whether the generation is current and its report can be sent. True with a missing companion or a Stop too: either still refuses the send.")] bool Sendable,
    IReadOnlyList<SendDocumentToolItem> Documents,
    [property: Description("The companions the Principal's rules require; the send is refused while any is in missingCompanions.")] IReadOnlyList<string> RequiredCompanions,
    IReadOnlyList<string> MissingCompanions,
    IReadOnlyList<SendFiledEstimateToolItem> FiledEstimates,
    IReadOnlyList<SendOfferedFileToolItem> OfferedFiles,
    [property: Description("The plan's removed addresses. Null when instruction message recipients are withheld without the Mail scope.")] IReadOnlyList<SendRemovalToolItem>? Removed,
    [property: Description("The plan's excluded addresses. Null when instruction message recipients are withheld without the Mail scope.")] IReadOnlyList<SendRemovalToolItem>? Excluded,
    IReadOnlyList<string> Warnings,
    [property: Description("The holds the plan names, which staff tick off before Send; pegasus_report_send records none.")] IReadOnlyList<string> Holds,
    [property: Description("A Stop that refuses the send; pegasus_report_send overrides no Stop.")] string? Stop,
    IReadOnlyList<string> AfterSendTasks);

internal sealed record SendTriageReplyToolResult(
    [property: Description("The reply the Triage's state offers: TriageChaser until its outcome is recorded, TriageOutcomeReply once Completed, and none once Cancelled.")] string? Purpose,
    [property: Description("Whether the outcome reply for the Triage's completion has been sent, so Reply with finding is no longer offered.")] bool OutcomeReplySent,
    [property: Description("Whether the reply's composer is offered now: the state has a reply, a mailbox can send, no send by this sender is in flight and the outcome reply is not sent.")] bool Offered,
    [property: Description("The sender's active correspondence send for the Triage's origin message, else its latest finished one, if any.")] Guid? OperationId,
    [property: Description("That send's state, as the staff send log shows it.")] string? OperationState);

internal sealed record SendPrepareToolResult(
    [property: Description("report, chaser, reply, reply_all, forward or triage_reply.")] string Mode,
    Guid CaseId,
    [property: Description("The Case's version, as the send's expectedVersion takes it; the Triage version for triage_reply.")] long CaseVersion,
    [property: Description("From is a default, not a rule: every send but Forward may leave any send-ready Outgoing mailbox. The default first. Forward's is the mailbox that holds the message, alone, and only while it can send.")] IReadOnlyList<SendMailboxToolItem> FromMailboxes,
    [property: Description("The addresses the dialogue starts on: a report's plan or a chaser's Case addresses. A retained message's recipients require the Mail scope. Null when not offered or withheld; an empty list has no recipients.")] IReadOnlyList<SendRecipientToolItem>? To,
    [property: Description("The Cc the dialogue starts on. A retained message's recipients require the Mail scope. Null when not offered or withheld; an empty list has no recipients.")] IReadOnlyList<SendRecipientToolItem>? Cc,
    [property: Description("The subject the dialogue starts on. A retained message's subject requires the Mail scope. Null when withheld or unavailable.")] string? Subject,
    [property: Description("The message the dialogue starts on, where the composer supplies one: the chaser or Triage outcome reply template. Null when no template is offered; the report's covering message is not included.")] string? Message,
    IReadOnlyList<SendAttachmentToolItem> Attachments,
    [property: Description("Whether the send takes To from the caller: required for chaser and forward, optional for triage_reply and report, never for reply or reply_all. A report uses its plan when both To and Cc are omitted.")] bool AcceptsTo,
    [property: Description("Whether the send takes Cc from the caller: chaser, forward, triage_reply and report; never reply or reply_all.")] bool AcceptsCc,
    [property: Description("reply_all: the mailbox the recipients were made for, the default sender, whose own address leaves To and Cc. Null when to is null.")] string? RecipientsForMailbox,
    Guid? MessageId,
    [property: Description("reply and reply_all: whether the message holds an open query on the Case, so pegasus_mail_send's markQueryDone applies. Null otherwise.")] bool? HoldsOpenQuery,
    [property: Description("report only: the send's plan and files. Null for the other modes.")] SendReportPreparationToolResult? Report,
    [property: Description("triage_reply only: which reply the Triage offers and whether it is offered now. Null for the other modes.")] SendTriageReplyToolResult? TriageReply);

internal sealed record SendStatusToolResult(
    Guid OperationId,
    [property: Description("Preparing, Creating draft, Draft ready, Sending, Submitted, Sent, Failed, Cancelled or Unknown, as the staff send log shows it.")] string State,
    [property: Description("What the state means, where the Sending doc states it: Submitted, Sent, Failed or Unknown. Null for a state still in progress and for Cancelled.")] string? Meaning,
    [property: Description("How far the operation got: CreateDraft, Attach, Send or ObserveSent.")] string? AttemptStage,
    [property: Description("Why a Failed or Unknown send stopped, as recorded.")] string? FailureCode,
    [property: Description("A Failed send's reason in the staff composer's own words. Null for any other state.")] string? FailureReason,
    [property: Description("What the send is recorded as: CaseReport, GeneralCorrespondence, CaseChaser, TriageChaser, TriageOutcomeReply or PhotoLink.")] string Purpose,
    [property: Description("The Case or Triage Case the send is filed against.")] Guid ContextId,
    Guid? OriginalRetainedMessageId,
    Guid ApprovedMailboxId,
    DateTimeOffset PreparedAtUtc,
    DateTimeOffset? SubmittedAtUtc,
    DateTimeOffset? ObservedSentAtUtc,
    long Version,
    [property: Description("Whether nothing was sent and the same send may be made again at once: a Failed stop proved to be before the send. False for Unknown, which is never resent; its key is replayed.")] bool MaySendAgain);

/// <summary>
/// What a send's dialogue starts with, and where a send got to: the reads
/// behind <c>pegasus_report_send</c> and <c>pegasus_mail_send</c>, through the
/// owners the staff pages read. Nothing is sent and no operation is changed.
/// </summary>
[McpServerToolType]
internal sealed class SendPreparationMcpTools(
    IGetCaseHeader getCaseHeader,
    ISearchCases searchCases,
    CaseReportActs reportActs,
    ICaseReportGenerationStore reportGenerations,
    IReportRecipientSuggestionQueries dispatchFacts,
    ICaseReportSendHistoryQueries sendHistory,
    IStaffMailSend staffMailSend,
    IStaffMailAttachmentResolver attachmentResolver,
    ICaseChaserRecipientQueries chaserRecipients,
    RenderEmailTemplate renderTemplate,
    IApprovedMailboxStore approvedMailboxes,
    ResolveCaseMailSender senders,
    ICaseInstructionEmailQueries caseSendFrom,
    GetRetainedMail getRetainedMail,
    IGetTriage getTriage,
    ICaseQueryStore caseQueries,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor)
{
    private static readonly string[] Modes = ["report", "chaser", "reply", "reply_all", "forward", "triage_reply"];

    /// <summary>What one mode's dialogue starts with.</summary>
    private sealed record Prepared(
        IReadOnlyList<SendMailboxToolItem> From,
        IReadOnlyList<SendRecipientToolItem>? To,
        IReadOnlyList<SendRecipientToolItem>? Cc,
        string? Subject,
        string? Message,
        IReadOnlyList<SendAttachmentToolItem> Attachments,
        bool AcceptsTo,
        bool AcceptsCc,
        string? RecipientsForMailbox,
        Guid? MessageId,
        bool? HoldsOpenQuery,
        SendReportPreparationToolResult? Report,
        SendTriageReplyToolResult? TriageReply,
        long Version);

    [McpServerTool(
        Name = "pegasus_send_prepare",
        Title = "Prepare a send",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Reads what a send's dialogue starts with, before anything is sent: mode report for pegasus_report_send; chaser, reply, reply_all, forward and triage_reply for pegasus_mail_send. All sends share one dialogue (From, To and Cc as editable boxes, Subject, Message, attachments), each with its own rules. From is a default, not a rule: every send but Forward may leave any send-ready Outgoing mailbox. Forward leaves the holding mailbox and shows only while it can send. Reply starts on the Reply-To addresses, else From; Reply all adds the original's To and Cc less the sending mailbox. A retained message's subject and recipients are carried only for a caller holding the Mail scope. A report's send gives the senders, the plan's To and Cc, the subject and the files; the covering message is the caller's own words, and required companions are ticked and fixed, the send refused while one is not generated. A chaser takes To from the caller, required; reply and reply_all take neither To nor Cc. Nothing is sent.")]
    public async Task<SendPrepareToolResult> PrepareAsync(
        [Description("report, chaser, reply, reply_all, forward or triage_reply.")] string mode,
        [Description(AutomationToolText.CaseId + " The Triage Case for triage_reply.")] Guid caseId,
        [Description("reply, reply_all and forward: the retained message answered or forwarded (pegasus_mail_get).")] Guid? messageId = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        [Description("report: the generation to send (pegasus_report_list); omit for the work's current generation.")] Guid? generationId = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_send_prepare",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var verb = mode?.Trim() ?? string.Empty;
                if (!Modes.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The mode must be one of: " + string.Join(", ", Modes) + ".");
                }

                if (messageId is not null && verb is not ("reply" or "reply_all" or "forward"))
                {
                    throw new McpException($"{verb} takes no messageId.");
                }

                if ((work is not null || generationId is not null) && verb != "report")
                {
                    throw new McpException("work and generationId apply to report.");
                }

                var actor = context.Actor;

                // A Triage Case is read as a Triage record, not as an instruction Case's header.
                if (verb == "triage_reply")
                {
                    return ToResult(verb, caseId, await TriageReplyAsync(actor, caseId, MayReadMail(context), cancellationToken));
                }

                var header = await getCaseHeader.ExecuteAsync(new(caseId, actor), cancellationToken)
                    ?? throw new McpException("The case was not found.");
                if (verb == "report")
                {
                    // The send's own gate: the report can be sent in the Case's state.
                    if (await reportActs.GetAccessAsync(actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen)
                    {
                        throw new McpException("The case was not found or its report cannot be sent in its state.");
                    }

                    return ToResult(verb, caseId, await ReportAsync(actor, header, work, generationId, MayReadMail(context), cancellationToken));
                }

                // Correspondence is filed against the instruction Case the caller names, as the mail send requires.
                var matches = await searchCases.ExecuteAsync(
                    new(actor, new CaseSearchFilters(CaseReference: header.Summary.Reference), PageSize: 2),
                    cancellationToken);
                if (!matches.Items.Any(item => item.CaseId == header.Summary.CaseId))
                {
                    throw new McpException("Correspondence is filed against an instruction Case; a Triage Case is answered with triage_reply.");
                }

                return verb == "chaser"
                    ? ToResult(verb, caseId, await ChaserAsync(actor, header, MayReadMail(context), cancellationToken))
                    : ToResult(verb, caseId, await RetainedReplyAsync(actor, verb, header, messageId, MayReadMail(context), cancellationToken));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_send_status",
        Title = "Check a send",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Checks the send operation by its identifier, the operationId pegasus_report_send and pegasus_mail_send return, without sending again. Each send is one durable operation; progress survives a restart without a second send. It answers the state as the staff send log shows it and what it means: Submitted is accepted by the provider and not yet sent; Sent is its exact Sent item matched; Failed is refused or stopped before the send, nothing sent; Unknown is an ambiguous answer to the send itself. An Unknown send is never resent; its key is replayed. An operation is answered to the sender who made it, the Automation Actor's to the Automation Actor and a person's to that person; to any other caller it is not found.")]
    public async Task<SendStatusToolResult> StatusAsync(
        [Description("The send operation, the operationId a send tool returned.")] Guid operationId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_send_status",
            AutomationMcpAuditor.Resource(operationId),
            async context =>
            {
                var id = AutomationMcpErrors.RequireId(operationId, "operation identifier");
                var operation = await staffMailSend.GetAsync(context.Actor, id, cancellationToken)
                    ?? throw new McpException("The send operation was not found.");

                return new SendStatusToolResult(
                    operation.Id,
                    OperatorLabels.StaffMail.State(operation.State),
                    operation.State switch
                    {
                        StaffMailState.Submitted => "The provider accepted it; not yet sent",
                        StaffMailState.Sent => "Its exact Sent item was matched",
                        StaffMailState.Failed => "Refused or stopped before the send; nothing was sent",
                        StaffMailState.Unknown => "Ambiguous answer to the send itself (server error, 408, 429, time-out)",
                        _ => null
                    },
                    operation.AttemptStage?.ToString(),
                    operation.FailureCode,
                    // The composer's words are a refused send's; an Unknown send is not one.
                    operation.State == StaffMailState.Failed && operation.FailureCode is { } refusedCode
                        ? OperatorLabels.StaffMail.Failure(refusedCode)
                        : null,
                    operation.Purpose.ToString(),
                    operation.ContextId,
                    operation.OriginalRetainedMessageId,
                    operation.ApprovedMailboxId,
                    operation.PreparedAtUtc,
                    operation.SubmittedAtUtc,
                    operation.ObservedSentAtUtc,
                    operation.Version,
                    // The proof a Failed send may be made again is the operation's stage: it had not reached the send.
                    operation.State == StaffMailState.Failed && StaffMailFailureCodes.IsPreSendStop(operation.FailureCode));
            },
            cancellationToken);
    }

    private static bool MayReadMail(AutomationActorContext context) =>
        context.Scopes.Contains(AutomationMcp.MailScope, StringComparer.Ordinal);

    private static SendPrepareToolResult ToResult(string verb, Guid caseId, Prepared prepared) =>
        new(
            verb,
            caseId,
            prepared.Version,
            prepared.From,
            prepared.To,
            prepared.Cc,
            prepared.Subject,
            prepared.Message,
            prepared.Attachments,
            prepared.AcceptsTo,
            prepared.AcceptsCc,
            prepared.RecipientsForMailbox,
            prepared.MessageId,
            prepared.HoldsOpenQuery,
            prepared.Report,
            prepared.TriageReply);

    /// <summary>
    /// Send report's dialogue: the Principal's plan for the work's report, read
    /// and completed as the Case page completes it, with the senders and the
    /// derived subject.
    /// </summary>
    private async Task<Prepared> ReportAsync(
        ActionActor actor,
        CaseHeader header,
        string? work,
        Guid? generationId,
        bool mayReadMail,
        CancellationToken cancellationToken)
    {
        var caseId = header.Summary.CaseId;
        var (selector, workName) = await AutomationCaseWork.ReadWorkAsync(getCaseHeader, caseId, actor, work, cancellationToken);
        var requested = generationId is { } named
            ? AutomationMcpErrors.RequireId(named, "generation identifier")
            : (Guid?)null;
        var generation = requested is { } wanted
            ? (await reportGenerations.ListAsync(actor, caseId, selector, cancellationToken))
                .FirstOrDefault(item => item.Id == wanted)
                ?? throw new McpException("The generation is not a report generation of this work.")
            : await reportGenerations.GetCurrentAsync(actor, caseId, selector, cancellationToken)
                ?? throw new McpException("The work has no report generation to send; generate the report first.");
        var read = await dispatchFacts.GetAsync(caseId, selector, cancellationToken)
            ?? throw new McpException("The report's recipients cannot be planned for this Case.");

        // The generation's own facts complete what the query reads, as the page does before it plans.
        var facts = read with
        {
            History = await sendHistory.GetAsync(caseId, selector, cancellationToken),
            ConfirmedArtifacts =
            [
                .. generation.Artifacts
                    .Where(CaseReportDeliveryPolicy.IsDeliverable)
                    .Select(artifact => artifact.Kind)
            ],
            InitialReport = generation.IsInitial
        };
        var plan = ReportDispatchPolicy.Plan(facts, timeProvider.GetUtcNow());
        var options = await senders.OptionsAsync(caseId, cancellationToken);
        var mayReadPlan = mayReadMail || (facts.Instruction is null && facts.OriginalSender is null);
        return new(
            DefaultFirst(options.Default?.Mailbox, options.Mailboxes),
            mayReadPlan ? [.. plan.To.Select(recipient => new SendRecipientToolItem(recipient.Address, recipient.Source))] : null,
            mayReadPlan ? [.. plan.Cc.Select(recipient => new SendRecipientToolItem(recipient.Address, recipient.Source))] : null,
            mayReadMail || options.ReplyTo is null ? CaseReportDeliveryPolicy.DerivedSubject(options.ReplyTo, facts) : null,
            null,
            [],
            true,
            true,
            null,
            null,
            null,
            new SendReportPreparationToolResult(
                workName,
                generation.Id,
                generation.Version,
                generation.IsInitial,
                CaseReportDeliveryPolicy.IsDeliverable(generation),
                [.. generation.Artifacts.Select(artifact => new SendDocumentToolItem(
                    artifact.Kind.ToString(),
                    artifact.Filing.ToString(),
                    artifact.FileName,
                    CaseReportDeliveryPolicy.IsDeliverable(artifact)))],
                [.. plan.RequiredCompanions.Select(kind => kind.ToString())],
                [.. plan.MissingCompanions.Select(kind => kind.ToString())],
                [.. plan.FiledEstimates.Select(estimate => new SendFiledEstimateToolItem(
                    estimate.OccurrenceId, estimate.Attachment.FileName, estimate.Provider))],
                [.. plan.OfferedFiles.Select(file => new SendOfferedFileToolItem(
                    file.OccurrenceId, file.Type.ToString(), file.Attachment.FileName, ReportDispatchPolicy.OffersTicked(file)))],
                mayReadPlan ? [.. plan.Removed.Select(removal => new SendRemovalToolItem(removal.Address, removal.Reason))] : null,
                mayReadPlan ? [.. plan.Excluded.Select(removal => new SendRemovalToolItem(removal.Address, removal.Reason))] : null,
                plan.Warnings,
                plan.Holds,
                plan.Stop,
                plan.AfterSendTasks),
            null,
            header.Workflow.Version);
    }

    /// <summary>
    /// Send chaser's dialogue, as its page prefills it: the Case's recorded
    /// addresses, the registration and claimant (or, with the Mail scope, the
    /// instruction e-mail's subject), the chaser's template, and the Case's
    /// files that may be attached.
    /// </summary>
    private async Task<Prepared> ChaserAsync(ActionActor actor, CaseHeader header, bool mayReadMail, CancellationToken cancellationToken)
    {
        var caseId = header.Summary.CaseId;
        var options = await senders.OptionsAsync(caseId, cancellationToken);
        var facts = new CaseChaserFacts(
            header.Summary.Registration,
            header.Workflow.DueWork?.MissingMaterialReason,
            header.Summary.Principal,
            header.Summary.Claimant);
        var recipients = await chaserRecipients.GetAsync(caseId, cancellationToken) ?? CaseChaserRecipients.None;
        return new(
            DefaultFirst(options.Default?.Mailbox, options.Mailboxes),
            [.. CaseChaserAddressing.To(recipients).Select(address => new SendRecipientToolItem(address, null))],
            null,
            mayReadMail || options.ReplyTo is null ? options.ReplySubject ?? facts.Subject() : null,
            await renderTemplate.ExecuteAsync(actor, EmailTemplatePurpose.CaseChaser, facts.Values(), cancellationToken),
            await AttachmentsAsync(actor, caseId, cancellationToken),
            true,
            true,
            null,
            null,
            null,
            null,
            null,
            header.Workflow.Version);
    }

    /// <summary>
    /// The Triage Case's reply, as its page starts it, and which reply the
    /// Triage offers now: the chaser until its outcome is recorded, Reply with
    /// finding once Completed and not yet sent.
    /// </summary>
    private async Task<Prepared> TriageReplyAsync(ActionActor actor, Guid caseId, bool mayReadMail, CancellationToken cancellationToken)
    {
        var triage = await getTriage.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The Triage record was not found.");
        if (triage.Record.Origin is not { } origin
            || origin.SourceIdentity.Channel != IntakeSourceChannel.Mailbox)
        {
            throw new McpException("A Triage reply answers the e-mail the Triage was opened from; this Triage has none.");
        }

        if (TriageLifecycleRules.ReplyPurpose(triage.Record.State) is not { } purpose)
        {
            throw new McpException("A cancelled Triage takes no reply.");
        }

        var detail = await getRetainedMail.ExecuteByOriginReceiptAsync(actor, origin.ReceiptId, cancellationToken)
            ?? throw new McpException("The Triage's originating retained message was not found.");
        var from = await AnswerMailboxesAsync(
            (await StaffMailAnswer.ForMessageAsync(detail, approvedMailboxes, cancellationToken)).Reply, triage.Record.CaseId, cancellationToken);
        var latest = await staffMailSend.GetLatestForOriginalAsync(actor, detail.Summary.Id, cancellationToken);
        var outcomeReplySent = TriageLifecycleRules.OutcomeReplySent(triage);
        var offered = from.Count > 0 && !outcomeReplySent && !StaffMailOperations.IsActive(latest);
        var findings = TriageOutcomeReply.ActiveFindings(triage.Findings);
        var message = purpose == StaffMailPurpose.TriageOutcomeReply && offered
            ? await renderTemplate.ExecuteAsync(actor, EmailTemplatePurpose.TriageOutcomeReply,
                new TriageOutcomeReply(triage.Record.NormalizedVehicleRegistration, findings.Count == 1 ? findings[0] : null).Values(), cancellationToken)
            : null;
        return new(
            from,
            mayReadMail ? [.. StaffMailReplyRecipients.TriageReply(detail).Select(recipient => new SendRecipientToolItem(recipient.Address, null))] : null,
            null,
            mayReadMail
                ? StaffMailReplySubject.For(detail.Summary.Subject, detail.Summary.SenderAddress, detail.Summary.EffectiveSenderAddress)
                : null,
            message,
            Attachments(await attachmentResolver.ListIntakeAsync(actor, origin.ReceiptId, cancellationToken)),
            true,
            true,
            null,
            detail.Summary.Id,
            null,
            null,
            new SendTriageReplyToolResult(
                purpose.ToString(),
                outcomeReplySent,
                offered,
                latest?.Id,
                latest is { } operation ? OperatorLabels.StaffMail.State(operation.State) : null),
            triage.Record.Version);
    }

    /// <summary>
    /// The message page's Reply, Reply all or Forward of one retained message, as
    /// its composer starts. The mail is filed against the instruction Case the
    /// caller names, at that Case's version, and the open query asked about is
    /// that Case's; the default sender follows the message's own Case, as the
    /// send's does. The message's subject and recipients are carried only to a
    /// caller holding the Mail scope.
    /// </summary>
    private async Task<Prepared> RetainedReplyAsync(
        ActionActor actor,
        string verb,
        CaseHeader header,
        Guid? messageId,
        bool mayReadMail,
        CancellationToken cancellationToken)
    {
        var id = messageId is { } named
            ? AutomationMcpErrors.RequireId(named, "retained message identifier")
            : throw new McpException($"{verb} needs messageId.");
        var detail = await getRetainedMail.ExecuteAsync(actor, id, cancellationToken)
            ?? throw new McpException("The retained message was not found.");
        var (holding, answer) = await StaffMailAnswer.ForMessageAsync(detail, approvedMailboxes, cancellationToken);
        var attachments = await AttachmentsAsync(actor, header.Summary.CaseId, cancellationToken);

        // The Case the mail is filed against, and its version as the send's expectedVersion takes it.
        var filedVersion = header.Workflow.Version;

        // Forward leaves the holding mailbox and shows only while it can send, and takes its own To.
        if (verb == "forward")
        {
            return new(
                holding is { CanSend: true } ? [new SendMailboxToolItem(holding.Id, holding.Address, true)] : [],
                null,
                null,
                mayReadMail ? StaffMailReplySubject.Forward(detail.Summary.Subject) : null,
                null,
                attachments,
                true,
                true,
                null,
                detail.Summary.Id,
                null,
                null,
                null,
                filedVersion);
        }

        var from = await AnswerMailboxesAsync(answer, detail.Summary.CaseId, cancellationToken);
        var defaultAddress = from.FirstOrDefault(mailbox => mailbox.IsDefault)?.Address;
        var (to, cc) = verb == "reply"
            ? StaffMailReplyRecipients.Reply(detail)
            : StaffMailReplyRecipients.ReplyAll(detail, defaultAddress);
        var holdsOpenQuery = await CaseQueryRules.HoldsOpenQueryAsync(caseQueries, header.Summary.CaseId, detail.Summary.Id, cancellationToken);
        return new(
            from,
            mayReadMail ? [.. to.Select(recipient => new SendRecipientToolItem(recipient.Address, null))] : null,
            mayReadMail ? [.. cc.Select(recipient => new SendRecipientToolItem(recipient.Address, null))] : null,
            mayReadMail
                ? StaffMailAnswer.OriginalSender(detail.Summary.MailboxAddress, detail.Summary.SenderAddress, detail.Summary.EffectiveSenderAddress) is not null
                    ? StaffMailReplySubject.For(detail.Summary.Subject, detail.Summary.SenderAddress, detail.Summary.EffectiveSenderAddress)
                    : StaffMailReplySubject.For(detail.Summary.Subject, null, null)
                : null,
            null,
            attachments,
            false,
            false,
            verb == "reply_all" && mayReadMail ? defaultAddress : null,
            detail.Summary.Id,
            holdsOpenQuery,
            null,
            null,
            filedVersion);
    }

    /// <summary>
    /// The mailboxes a reply may leave from, the default first: the message's
    /// send-ready choices, with the Principal's Send from as the default where
    /// no mailbox holding it is.
    /// </summary>
    private async Task<IReadOnlyList<SendMailboxToolItem>> AnswerMailboxesAsync(
        StaffMailAnswer answer,
        Guid? caseId,
        CancellationToken cancellationToken)
    {
        if (!answer.CanSend)
        {
            return [];
        }

        var resolved = await answer.OrSendFromAsync(caseSendFrom, caseId, cancellationToken);
        return DefaultFirst(resolved.Default, resolved.Choices);
    }

    /// <summary>The Case's files a mail send may attach, as the composer lists them.</summary>
    private async Task<IReadOnlyList<SendAttachmentToolItem>> AttachmentsAsync(ActionActor actor, Guid caseId, CancellationToken cancellationToken) =>
        Attachments(await attachmentResolver.ListCaseAsync(actor, caseId, cancellationToken));

    private static IReadOnlyList<SendAttachmentToolItem> Attachments(IReadOnlyList<StaffMailAttachmentOption> options) =>
        [.. options.Select(option => new SendAttachmentToolItem(option.SourceId, option.FileName, option.MediaType, option.ContentLength))];

    private static IReadOnlyList<SendMailboxToolItem> DefaultFirst(ApprovedMailbox? defaultMailbox, IReadOnlyList<ApprovedMailbox> mailboxes) =>
        [.. mailboxes
            .OrderByDescending(mailbox => defaultMailbox is not null && mailbox.Id == defaultMailbox.Id)
            .Select(mailbox => new SendMailboxToolItem(mailbox.Id, mailbox.Address, defaultMailbox is not null && mailbox.Id == defaultMailbox.Id))];
}
