using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

internal sealed record TriageListToolResult(
    IReadOnlyList<TriageSummary> Items,
    string? NextCursor,
    int Limit,
    string CorrelationId);

internal sealed record TriageDetailToolResult(TriageDetail Detail, string CorrelationId);

internal enum TriageLinkAction
{
    Link,
    Unlink
}

internal enum TriageAssignAction
{
    Assign,
    Unassign
}

/// <summary>
/// Triage automation: every tool calls
/// the same Core query or command staff use on a Triage Case, under
/// <c>automation.intake</c>, identifying the Triage by its Case id. A mutation
/// presents a Triage lease from <c>pegasus_edit_begin</c>, or holds the lease
/// for its one command when none is presented, which is how staff change a
/// Triage too. Each mutation returns the updated Triage detail.
/// </summary>
[McpServerToolType]
internal sealed class TriageMcpTools(
    ListTriagePage listTriage,
    IGetTriage getTriage,
    GetIntakeSourceMetadata getSourceMetadata,
    IDownloadIntakeSource downloadSource,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    IAwaitTriageInformation awaitInformation,
    IRecordTriageFinding recordFinding,
    ISupersedeTriageFinding supersedeFinding,
    ILinkTriageResponseEvidence linkResponse,
    IUnlinkTriageResponseEvidence unlinkResponse,
    ICompleteTriage complete,
    ICancelTriage cancel,
    IReopenTriage reopen,
    ILinkTriageCase linkCase,
    IUnlinkTriageCase unlinkCase,
    IAssignTriage assign,
    UnassignTriage unassign,
    AddTriageNote addNote,
    FindTriageReplay findReplay,
    ICaseEngineerChoices engineerChoices,
    Pegasus.Web.Presentation.OneCommandEdit leases,
    AutomationMcpAuditor auditor)
{
    private const string TriageIdDescription = "The Triage Case identifier (caseId from pegasus_triage_list).";
    private const string VersionDescription = "The Triage version the caller observed; a stale value fails closed.";
    private const string NoteVersionDescription = "The Triage version the caller observed. It is not checked: the note is added whatever the Triage's version is now. A retry sends the same value.";
    private const string ReasonDescription = "Why, for the Triage history (at most 500 characters).";
    private const string HeldLeaseDescription = AutomationToolText.TriageLeaseToken;
    private const string LeaseDescription = HeldLeaseDescription + " An identical committed retry without a lease replays without claiming one and returns current Triage detail, not the original snapshot.";

    [McpServerTool(Name = "pegasus_triage_list", Title = "List Triage work", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Lists a bounded page of Triage records. Each item carries caseId (the Triage Case id), its t. reference, state and version; filter by state, list only those still being worked (activeOnly), or find one Triage Case by its exact t. reference, and pass an item's caseId as caseId to pegasus_triage_get.")]
    public async Task<TriageListToolResult> ListAsync(
        [Description("Optional state filter: Open, AwaitingInformation, FindingRecorded, Completed or Cancelled.")] string? state = null,
        [Description("Only the Triage Cases still being worked (Open, AwaitingInformation, FindingRecorded), as the Cases page's Triage tab lists them; a Completed or Cancelled Triage Case is found without it. Not with state.")] bool activeOnly = false,
        [Description("Optional exact Triage reference, as written on the Case (t. followed by the Case/PO). A cursor belongs to the state and reference it was returned for.")] string? reference = null,
        [Description(AutomationToolText.Cursor)] string? cursor = null,
        [Description(AutomationToolText.PageSize)] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync("pegasus_triage_list", "triage",
            async context =>
            {
                TriageState? parsedState = string.IsNullOrWhiteSpace(state)
                    ? null
                    : AutomationMcpErrors.ParseName<TriageState>(state, "The Triage state is not recognized: Open, AwaitingInformation, FindingRecorded, Completed or Cancelled.");
                if (activeOnly && parsedState is not null)
                {
                    throw new McpException("Give state or activeOnly, not both.");
                }

                var effectiveLimit = CursorPaging.NormalizeLimit(limit);
                var result = await listTriage.ExecuteAsync(
                    new(context.Actor, parsedState, cursor, effectiveLimit, reference, activeOnly), cancellationToken);
                return new TriageListToolResult(
                    result.Items,
                    result.NextCursor,
                    effectiveLimit,
                    context.TraceIdentifier);
            }, cancellationToken);
    }

    [McpServerTool(Name = "pegasus_triage_get", Title = "Get Triage detail", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Gets one exact Triage record with findings, response evidence, candidates and immutable history.")]
    public async Task<TriageDetailToolResult> GetAsync(
        [Description(TriageIdDescription)] Guid caseId,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync("pegasus_triage_get", AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "Triage identifier");
                var detail = await getTriage.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The Triage record was not found.");
                return new TriageDetailToolResult(detail, context.TraceIdentifier);
            }, cancellationToken);
    }

    [McpServerTool(Name = "pegasus_triage_source_download", Title = "Download Triage source", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Returns the retained origin source of a Triage record as native content: an image as a JPEG image block re-encoded to fit maxInlineBytes, a PDF as its page text, a small text file as text; anything else as metadata only. Every result carries the file name, media type, size, SHA-256 and an authenticated contentUrl for the original bytes (same bearer token, Intake scope).")]
    public async Task<CallToolResult> DownloadSourceAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync("pegasus_triage_source_download", AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "Triage identifier");
                var detail = await getTriage.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The Triage record was not found.");
                var origin = detail.Record.Origin
                    ?? throw new McpException("The Triage record has no retained intake source.");
                return await IntakeSourceMcpContent.DownloadAsync(getSourceMetadata, downloadSource, images, pdfText,
                    origin.ReceiptId, context.Actor, maxInlineBytes,
                    context.TraceIdentifier, cancellationToken);
            }, cancellationToken);
    }

    [McpServerTool(Name = "pegasus_triage_await_information", Title = "Mark Triage awaiting information", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Marks the Triage Awaiting information, which only Automation does; it writes its own history text and takes no reason.")]
    public Task<TriageDetailToolResult> AwaitInformationAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_await_information", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, token) => awaitInformation.ExecuteAsync(new(caseId, expectedVersion, actor, key) { EditLeaseToken = token }, cancellationToken), cancellationToken,
            async (actor, key) => await findReplay.StateAsync(new(caseId, expectedVersion, actor, key, AwaitTriageInformation.Reason), TriageState.AwaitingInformation, cancellationToken) is not null);

    [McpServerTool(Name = "pegasus_triage_record_finding", Title = "Record Triage finding", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Records a Triage finding (roadworthiness and/or assessment) with a reason. Name supersedesFindingId to supersede an earlier finding instead of adding one; the earlier finding stays in history.")]
    public Task<TriageDetailToolResult> RecordFindingAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description(ReasonDescription)] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("Roadworthy or Unroadworthy; omit when the finding is assessment only.")] RoadworthinessFinding? roadworthiness = null,
        [Description("The assessment finding; omit when the finding is roadworthiness only.")] AssessmentFinding? assessment = null,
        [Description("The earlier finding this one supersedes; omit to add a finding.")] Guid? supersedesFindingId = null,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_record_finding", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, token) => supersedesFindingId is { } supersedes
                ? supersedeFinding.ExecuteAsync(new(caseId, expectedVersion, actor, key, reason, roadworthiness, assessment, AutomationMcpErrors.RequireId(supersedes, "superseded finding identifier")) { EditLeaseToken = token }, cancellationToken)
                : recordFinding.ExecuteAsync(new(caseId, expectedVersion, actor, key, reason, roadworthiness, assessment, null) { EditLeaseToken = token }, cancellationToken),
            cancellationToken,
            async (actor, key) => await findReplay.FindingAsync(new(caseId, expectedVersion, actor, key, reason, roadworthiness, assessment, supersedesFindingId), cancellationToken) is not null);

    [McpServerTool(Name = "pegasus_triage_response_evidence", Title = "Link or unlink Triage response evidence", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Link attaches exact sent evidence (and the poll outcome it answers) to the Triage as its response; Unlink detaches that evidence. The candidates are listed by pegasus_triage_get.")]
    public Task<TriageDetailToolResult> ResponseEvidenceAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description("Link or Unlink.")] string action,
        [Description("The sent evidence identifier.")] Guid sentEvidenceId,
        [Description(ReasonDescription)] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("Link only: the poll outcome the evidence answers.")] Guid? pollOutcomeId = null,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        var parsedAction = ParseAction(action);
        return MutateAsync("pegasus_triage_response_evidence", caseId, expectedVersion, operationKey, editLeaseToken,
            async (actor, key, token) =>
            {
                if (parsedAction == TriageLinkAction.Link)
                {
                    var outcome = pollOutcomeId
                        ?? throw new McpException("Link needs the pollOutcomeId the evidence answers.");
                    await linkResponse.ExecuteAsync(new(caseId, AutomationMcpErrors.RequireId(outcome, "poll outcome identifier"), sentEvidenceId, expectedVersion, actor, key, reason) { EditLeaseToken = token }, cancellationToken);
                }
                else
                {
                    await unlinkResponse.ExecuteAsync(new(caseId, sentEvidenceId, expectedVersion, actor, key, reason) { EditLeaseToken = token }, cancellationToken);
                }
            }, cancellationToken,
            async (actor, key) => parsedAction == TriageLinkAction.Link
                ? await findReplay.LinkAsync(new(caseId, AutomationMcpErrors.RequireId(pollOutcomeId ?? throw new McpException("Link needs the pollOutcomeId the evidence answers."), "poll outcome identifier"), sentEvidenceId, expectedVersion, actor, key, reason), cancellationToken) is not null
                : await findReplay.UnlinkAsync(new(caseId, sentEvidenceId, expectedVersion, actor, key, reason), cancellationToken) is not null);
    }

    [McpServerTool(Name = "pegasus_triage_complete", Title = "Complete Triage", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Completes the Triage, as the staff action does; it writes its own history text and takes no reason.")]
    public Task<TriageDetailToolResult> CompleteAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_complete", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, token) => complete.ExecuteAsync(new(caseId, expectedVersion, actor, key) { EditLeaseToken = token }, cancellationToken), cancellationToken,
            async (actor, key) => await findReplay.StateAsync(new(caseId, expectedVersion, actor, key, CompleteTriage.Reason), TriageState.Completed, cancellationToken) is not null);

    [McpServerTool(Name = "pegasus_triage_cancel", Title = "Cancel Triage", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Cancels the Triage with a reason. A cancelled Triage can be reopened.")]
    public Task<TriageDetailToolResult> CancelAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description(ReasonDescription)] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_cancel", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, token) => cancel.ExecuteAsync(new(caseId, expectedVersion, actor, key, reason) { EditLeaseToken = token }, cancellationToken), cancellationToken,
            async (actor, key) => await findReplay.StateAsync(new(caseId, expectedVersion, actor, key, reason), TriageState.Cancelled, cancellationToken) is not null);

    [McpServerTool(Name = "pegasus_triage_reopen", Title = "Reopen Triage", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Reopens a completed or cancelled Triage with a reason.")]
    public Task<TriageDetailToolResult> ReopenAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description(ReasonDescription)] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(LeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_reopen", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, token) => reopen.ExecuteAsync(new(caseId, expectedVersion, actor, key, reason) { EditLeaseToken = token }, cancellationToken), cancellationToken,
            async (actor, key) => await findReplay.StateAsync(new(caseId, expectedVersion, actor, key, reason), TriageState.Open, cancellationToken) is not null);

    [McpServerTool(Name = "pegasus_triage_case_link", Title = "Link or unlink Triage and instruction Case", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Link joins the Triage to the instruction Case it belongs with; Unlink separates them. Both records change, so both versions are checked. Linking closes an open Triage, Completed with a finding and Cancelled without, with a history reason naming the Case; a closed one stays as it is. Linking copies the Triage Case's current photographs, documents and correspondence onto the Case in document order, skipping content the Case holds, and fills the Case's empty roadworthiness and repair outcome cells once from a finding. An unlink undoes nothing; pegasus_triage_reopen is the way back.")]
    public Task<TriageDetailToolResult> CaseLinkAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description("The instruction Case identifier.")] Guid instructionCaseId,
        [Description("Link or Unlink.")] string action,
        [Description(VersionDescription)] long expectedTriageVersion,
        [Description("The instruction Case version the caller observed; a stale value fails closed unless the write runs under an edit lease already held.")] long expectedCaseVersion,
        [Description(ReasonDescription)] string reason,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description(HeldLeaseDescription)] string? editLeaseToken = null,
        [Description("The instruction Case's edit lease token from pegasus_edit_begin; omit it and the tool runs under the Case lease the member of staff you act as already holds (a colleague's lease refuses the call), or else holds that authority for this one command.")] string? caseEditLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        var parsedAction = ParseAction(action);
        return MutateAsync("pegasus_triage_case_link", caseId, expectedTriageVersion, operationKey, editLeaseToken,
            (actor, key, token) => leases.RunCaseAsync(
                AutomationMcpErrors.RequireId(instructionCaseId, "instruction Case identifier"),
                expectedCaseVersion,
                caseEditLeaseToken,
                actor,
                key,
                async caseToken =>
                {
                    if (parsedAction == TriageLinkAction.Link)
                    {
                        await linkCase.ExecuteAsync(new(caseId, instructionCaseId, expectedTriageVersion, expectedCaseVersion, actor, key, reason, caseToken) { EditLeaseToken = token }, cancellationToken);
                    }
                    else
                    {
                        await unlinkCase.ExecuteAsync(new(caseId, instructionCaseId, expectedTriageVersion, expectedCaseVersion, actor, key, reason, caseToken) { EditLeaseToken = token }, cancellationToken);
                    }
                    return true;
                },
                cancellationToken),
            cancellationToken,
            hasReplay: async (actor, key) => await findReplay.CaseLinkAsync(
                new(caseId, instructionCaseId, expectedTriageVersion, expectedCaseVersion, actor, key, reason, string.Empty),
                parsedAction == TriageLinkAction.Link, cancellationToken) is not null,
            validate: (actor, key) =>
            {
                // The refusals the claim would otherwise hide behind an edit
                // conflict: the identifier's own sentence first, then Core's
                // check of everything but the Case token, which the one-command
                // edit obtains after this and Core still requires on execution.
                AutomationMcpErrors.RequireId(instructionCaseId, "instruction Case identifier");
                TriageLifecycleRules.ValidateCaseLinkArguments(new(
                    caseId, instructionCaseId, expectedTriageVersion, expectedCaseVersion, actor, key, reason,
                    string.Empty));
                return Task.CompletedTask;
            });
    }

    [McpServerTool(Name = "pegasus_triage_assign", Title = "Assign or unassign Triage", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Assign names the member of staff who owns the Triage, chosen from the enabled staff the Triage page offers; Unassign removes the assignee. The assignee is separate from whom this connection acts as, and neither takes a reason: each writes its own history text, as the staff actions do.")]
    public Task<TriageDetailToolResult> AssignAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(VersionDescription)] long expectedVersion,
        [Description("Assign or Unassign.")] string action,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("Assign only: the staff identifier of an enabled member of staff, from pegasus_vocabulary_get staff.")] Guid? assigneeId = null,
        [Description(HeldLeaseDescription)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        var parsedAction = AutomationMcpErrors.ParseName<TriageAssignAction>(action, "action must be Assign or Unassign.");
        async Task<bool> HasReplayAsync(ActionActor actor, string key) =>
            await findReplay.AssignmentAsync(
                new(caseId, expectedVersion, actor, key, UnassignTriage.Reason),
                parsedAction == TriageAssignAction.Assign ? assigneeId : null, cancellationToken) is not null;

        return MutateAsync("pegasus_triage_assign", caseId, expectedVersion, operationKey, editLeaseToken,
            async (actor, key, token) =>
            {
                if (parsedAction == TriageAssignAction.Unassign)
                {
                    await unassign.ExecuteAsync(new(caseId, expectedVersion, actor, key) { EditLeaseToken = token }, cancellationToken);
                    return;
                }

                await assign.ExecuteAsync(new(caseId, expectedVersion, assigneeId!.Value, actor, key, string.Empty) { EditLeaseToken = token }, cancellationToken);
            }, cancellationToken,
            hasReplay: HasReplayAsync,
            validate: async (actor, key) =>
            {
                if (parsedAction == TriageAssignAction.Unassign)
                {
                    if (assigneeId is not null)
                    {
                        throw new McpException("Unassign takes no assigneeId.");
                    }

                    return;
                }

                // The assignee is chosen from the eligible roster, as on the
                // Triage page; a choice outside it is no choice.
                var staffId = assigneeId ?? throw new McpException("Assign needs assigneeId.");
                TriageLifecycleRules.ValidateAssign(new(caseId, expectedVersion, staffId, actor, key, string.Empty));
                if (string.IsNullOrWhiteSpace(editLeaseToken) && await HasReplayAsync(actor, key))
                {
                    return;
                }
                var roster = await engineerChoices.GetAsync(actor, cancellationToken);
                if (roster.All(choice => choice.StaffId != staffId))
                {
                    throw new McpException("The assignee is not an enabled member of staff.");
                }
            });
    }

    [McpServerTool(Name = "pegasus_triage_note_add", Title = "Add Triage note", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Adds a note to the Triage's permanent history, as a member of staff adds one: append-only, recorded under whom this connection acts as, never edited or replaced; a correction is another note. It needs no edit lease and leaves the Triage's version as it is, so it is taken while somebody edits the Triage. At most 500 characters.")]
    public Task<TriageDetailToolResult> AddNoteAsync(
        [Description(TriageIdDescription)] Guid caseId,
        [Description(NoteVersionDescription)] long expectedVersion,
        [Description("The note text, at most 500 characters.")] string note,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("Not needed: a note takes no edit lease.")] string? editLeaseToken = null,
        CancellationToken cancellationToken = default) =>
        MutateAsync("pegasus_triage_note_add", caseId, expectedVersion, operationKey, editLeaseToken,
            (actor, key, _) => addNote.ExecuteAsync(new(caseId, expectedVersion, actor, key, note), cancellationToken),
            cancellationToken,
            leased: false);

    private async Task<TriageDetailToolResult> MutateAsync(
        string tool,
        Guid caseId,
        long expectedVersion,
        string operationKey,
        string? editLeaseToken,
        Func<ActionActor, string, string, Task> action,
        CancellationToken cancellationToken,
        Func<ActionActor, string, Task<bool>>? hasReplay = null,
        Func<ActionActor, string, Task>? validate = null,
        bool leased = true)
    {
        return await auditor.CallAsync(tool, AutomationMcpAuditor.Resource(caseId), operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "Triage identifier");
                // Run the act's argument check, when supplied, before claiming
                // either authority so an edit conflict cannot hide its refusal.
                if (validate is not null)
                {
                    await validate(context.Actor, key);
                }

                if (!leased)
                {
                    await action(context.Actor, key, string.Empty);
                }
                else if (!string.IsNullOrWhiteSpace(editLeaseToken)
                    || hasReplay is null
                    || !await hasReplay(context.Actor, key))
                {
                    await leases.RunScopeAsync(
                        EditScopeKind.Triage,
                        caseId,
                        expectedVersion,
                        editLeaseToken,
                        context.Actor,
                        key,
                        async token =>
                        {
                            await action(context.Actor, key, token);
                            return true;
                        },
                        cancellationToken);
                }
                var detail = await getTriage.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The updated Triage record was not found.");
                return new TriageDetailToolResult(
                    detail,
                    AutomationMcpAuditor.CorrelationId(context, key));
            }, cancellationToken);
    }

    private static TriageLinkAction ParseAction(string? action) =>
        AutomationMcpErrors.ParseName<TriageLinkAction>(action, "action must be Link or Unlink.");
}
