using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Tasks;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record CaseActionToolResult(
    Guid CaseId,
    string Action,
    [property: Description("The Case's version after the act; for create_audit and undo_audit the version that act committed, also on a retry: read pegasus_case_get before the next write.")] long CaseVersion,
    [property: Description("The Case's state after the act; for create_audit and undo_audit the state that act committed, also on a retry.")] string State,
    [property: Description("Whether the Case holds an open query now, also on a retry.")] bool HasOpenQuery,
    Guid? ReplacementCaseId,
    string? ReplacementCaseReference,
    [property: Description("create_audit: the Audit work the Case gained.")] Guid? AuditWorkId,
    [property: Description("create_audit: that Audit report's reference: a.{Case/PO} on an Inspection + Audit Case; on a standalone Audit Case the Case/PO with ap. in place of its a.")] string? AuditReference,
    Guid? VehicleLookupWorkItemId,
    [property: Description("vehicle_history_check: recorded (the Vehicle history text now holds Experian's wording) or not_found (Experian holds no vehicle for the registration; nothing was written).")] string? VehicleHistoryCheck,
    string? PrimaryReport,
    string? PrimaryReportResult,
    IReadOnlyList<AuditReplacementToolDocument>? PrimaryReportDocuments,
    string OperationKey,
    bool IsReplay = false);

internal sealed record AuditReplacementToolDocument(
    string Kind, string? Outcome, Guid? GenerationId,
    IReadOnlyList<ReportReadinessToolItem> Reasons, string? Filing, string? Failure);

/// <summary>
/// Automation Actor Case lifecycle: the Actions-menu acts a
/// member of staff takes on a Case, each through the same Core command, edit
/// lease, version and operation-key guards as the staff Workflow, Closure,
/// Tasks and Vehicle pages and the Case page's Create audit. The Automation
/// Actor does anything a staff member can on the Case (operator, 7 October
/// 2026); Core alone decides which act a state allows.
/// </summary>
[McpServerToolType]
internal sealed class CaseLifecycleMcpTools(
    IHoldCase holdCase,
    IReleaseCase releaseCase,
    ITransitionCase transitionCase,
    IAssignCaseEngineer assignEngineer,
    AuthoriseGarage authoriseGarage,
    UndoGarageAuthorisation undoGarageAuthorisation,
    ICreateLinkedReplacement createLinkedReplacement,
    ICloseCase closeCase,
    IReopenCase reopenCase,
    ReturnCaseToEngineer returnToEngineer,
    ICreateAudit createAudit,
    UndoAudit undoAudit,
    IRequestVehicleLookup requestVehicleLookup,
    RunVehicleHistoryCheck runVehicleHistoryCheck,
    IRecordManualCaseChase recordManualChase,
    ICaseWorkflowQueries workflowQueries,
    FindCaseActionReplay findReplay,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases,
    ILogger<CaseLifecycleMcpTools> logger)
{
    private static readonly Action<ILogger, Guid, Exception?> LogReplacementFailure = LoggerMessage.Define<Guid>(
        LogLevel.Error, new EventId(0, "AuditReplacementFailed"), "Audit replacement failed for Case {CaseId}");
    private const string HistoryRecorded = "recorded";
    private static readonly string[] Actions =
    [
        "hold", "release_hold", "return_to_review", "assign_engineer", "return_to_engineer",
        "close", "reopen", "create_linked_replacement", "create_audit", "undo_audit",
        "vehicle_lookup", "vehicle_history_check", "manual_chase",
        "authorise_garage", "undo_garage_authorisation",
    ];

    [McpServerTool(
        Name = "pegasus_case_action",
        Title = "Act on case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Takes one Case lifecycle act a member of staff takes from the Case's Actions menu: hold (reason, optional reviewOn), release_hold (reason), return_to_review (reason; from With Engineer or Report sent, when the Case's own completeness facts allow), assign_engineer (optional engineerId, omitted for Unassigned; from Review, moving the Case to With Engineer, or within With Engineer; no reason, Core records who it went to), return_to_engineer (reason; from Report sent), close (reason, outcome), reopen (reason, destination), create_linked_replacement (reason, replacementPrincipalCode; Correct principal, refused on a Case that came in through the Principal API), create_audit (an Inspection + Audit Case, or a standalone Audit Case other than a garage Audit, gains one more Audit work; the result's auditReference is that report's reference and the Case/PO is unchanged; with Cases alone it stales an unsent primary report that the Audit changes; with Documents too it also renders a replacement when the old report was deliverable), undo_audit (reason, auditWorkId from pegasus_case_get, before its report is sent and outside Held; an unsent primary report that omitted parts because the Audit followed it goes stale or is rendered again, as create_audit does), vehicle_lookup (registration; queues one DVLA/DVSA lookup), vehicle_history_check (registration; runs one Experian check of the current work's accepted registration for write-off records and replaces its Vehicle history text with the result, as the Case page's Run Experian check does; fails when Experian is not connected or cannot answer), manual_chase (chaseChannel, chaseRecipient, chaseOutcome, optional chaseNote; a Not ready Case's due work), authorise_garage (no reason; on a Garage authorisation and invoice Audit that is With Engineer with an Engineer, not yet authorised and without a total loss or cash in lieu outcome; the Case stays With Engineer and its next report is the initial report, whose accepted send puts the Case on hold awaiting the repair invoice until a confirmed Repair invoice is filed) or undo_garage_authorisation (reason; once the garage is authorised, while the Case is not held; a current initial report goes stale). pegasus_case_get shows auditWorkflow and garageAuthorisedAtUtc. Queries are pegasus_case_query. A Case is never deleted. Needs the expected case version; a write keeps the lease it ran under. Returns the Case's new version and state and any identifier the act created.")]
    public async Task<CaseActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description("Caller idempotency key prefixed 'mcp:'. The same call again answers from the record with isReplay true, except a vehicle_history_check that answered not_found, which wrote nothing and runs again, and a create_audit or undo_audit whose replacement report is not recorded, which needs its lease.")] string operationKey,
        [Description("The act: hold, release_hold, return_to_review, assign_engineer, return_to_engineer, close, reopen, create_linked_replacement, create_audit, undo_audit, vehicle_lookup, vehicle_history_check, manual_chase, authorise_garage or undo_garage_authorisation.")] string action,
        [Description("Why (case history reason, at most 500 characters). Required for every act except assign_engineer, create_audit, vehicle_lookup, vehicle_history_check, manual_chase and authorise_garage, which take none.")] string? reason = null,
        [Description("assign_engineer: the staff identifier of the Engineer to assign, from pegasus_vocabulary_get staff; the account must exist and be enabled. Omitted, the Case is Unassigned.")] Guid? engineerId = null,
        [Description("hold: the optional date, yyyy-MM-dd (Europe/London, today or later), to look at the Case again; it is the held Case's due date in the Work Centre. Nothing is sent on it.")] string? reviewOn = null,
        [Description("close: the terminal outcome, PrincipalCancelled or CollisionEngineersRejected (which one the Case's state allows is Core's decision). Created in error is the create_linked_replacement act, and a Case cancelled by unlinking its e-mail is closed by unlinking it.")] string? outcome = null,
        [Description("reopen: where the closed Case goes, one of NotReady, Review, ReportPreparation (Unassigned when the Case has no Engineer) or ReportSent (needs linked report-Sent evidence or an active report-sent mark). A Case created in error is never reopened.")] string? destination = null,
        [Description("create_linked_replacement: the Principal code of the corrected replacement Case.")] string? replacementPrincipalCode = null,
        [Description("vehicle_lookup and vehicle_history_check: the Case's accepted registration.")] string? registration = null,
        [Description("manual_chase: how the chase was made, for example phone or e-mail (at most 100 characters).")] string? chaseChannel = null,
        [Description("manual_chase: who or which address was chased (at most 500 characters).")] string? chaseRecipient = null,
        [Description("manual_chase: what the chase achieved (at most 500 characters).")] string? chaseOutcome = null,
        [Description("manual_chase: an optional note about the chase (at most 1000 characters).")] string? chaseNote = null,
        [Description("undo_audit: auditWorkId from pegasus_case_get.")] Guid? auditWorkId = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_case_action",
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

                // Every input is checked before the lease is claimed, so a
                // malformed call claims nothing.
                var reasonText = verb switch
                {
                    // Core composes Assign Engineer's history reason.
                    // And Authorise garage's.
                    "create_audit" or "vehicle_lookup" or "vehicle_history_check" or "manual_chase" or "assign_engineer"
                        or "authorise_garage" => string.Empty,
                    _ => string.IsNullOrWhiteSpace(reason)
                        ? throw new McpException($"The {verb} action needs a reason.")
                        : reason,
                };
                if (reasonText.Length > 0)
                {
                    CaseLifecycleRules.ValidateReason(reasonText, nameof(reason));
                }
                var auditToUndo = verb == "undo_audit"
                    ? AutomationMcpErrors.RequireId(auditWorkId.GetValueOrDefault(), nameof(auditWorkId))
                    : Guid.Empty;
                // Staff press Generate report; a connector needs the Documents grant to.
                var rendersReplacement = context.Scopes.Contains(AutomationMcp.DocumentsScope, StringComparer.Ordinal);
                var holdReview = verb == "hold" ? AutomationMcpErrors.OptionalDate(reviewOn, $"The {nameof(reviewOn)} value must be a yyyy-MM-dd date.") : null;
                var closure = verb == "close" ? ParseClosureOutcome(outcome) : default;
                var reopenTo = verb == "reopen" ? ParseReopenDestination(destination) : default;
                // An omitted engineerId hands the Case to Unassigned (#1213).
                Guid? engineer = verb == "assign_engineer" && engineerId is { } id
                    ? AutomationMcpErrors.RequireId(id, nameof(engineerId))
                    : null;
                var principalCode = verb == "create_linked_replacement"
                    ? string.IsNullOrWhiteSpace(replacementPrincipalCode)
                        ? throw new McpException("The create_linked_replacement action needs replacementPrincipalCode.")
                        : replacementPrincipalCode
                    : string.Empty;
                var lookupRegistration = verb is "vehicle_lookup" or "vehicle_history_check"
                    ? string.IsNullOrWhiteSpace(registration)
                        ? throw new McpException($"The {verb} action needs registration.")
                        : registration
                    : string.Empty;
                if (verb == "manual_chase"
                    && (string.IsNullOrWhiteSpace(chaseChannel)
                        || string.IsNullOrWhiteSpace(chaseRecipient)
                        || string.IsNullOrWhiteSpace(chaseOutcome)))
                {
                    throw new McpException("The manual_chase action needs chaseChannel, chaseRecipient and chaseOutcome.");
                }

                var actor = context.Actor;
                var callerRequestHash = AutomationReplayHash.For("pegasus_case_action", actor, new
                {
                    expectedVersion, action, reason, engineerId, reviewOn, outcome, destination, replacementPrincipalCode,
                    registration, chaseChannel, chaseRecipient, chaseOutcome, chaseNote, auditWorkId,
                    // The grant the replacement report is rendered under.
                    RendersReplacement = verb is "create_audit" or "undo_audit" && rendersReplacement
                });
                var replayed = await FindReplayAsync(caseId, key, actor, callerRequestHash, verb,
                    verb == "reopen" ? reopenTo : null, cancellationToken);
                var created = replayed ?? await leases.RunCaseAsync(
                    caseId,
                    expectedVersion,
                    editLeaseToken,
                    actor,
                    key,
                    async token =>
                    {
                        switch (verb)
                        {
                            case "hold":
                                await holdCase.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, holdReview) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "release_hold":
                                await releaseCase.ExecuteAsync(
                                    new ChangeCaseStateRequest(caseId, expectedVersion, actor, key, reasonText, token) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "return_to_review":
                                await transitionCase.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token,
                                        CaseTransitionDestination.Review) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "assign_engineer":
                                await assignEngineer.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, engineer) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "return_to_engineer":
                                await returnToEngineer.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "authorise_garage":
                                await authoriseGarage.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "undo_garage_authorisation":
                                await undoGarageAuthorisation.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "close":
                                await closeCase.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, closure) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "reopen":
                                await reopenCase.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, reopenTo) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                            case "create_linked_replacement":
                                var replacement = await createLinkedReplacement.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, principalCode) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.Replacement(replacement);
                            case "undo_audit":
                                var undone = await undoAudit.ExecuteAsync(
                                    new(caseId, expectedVersion, actor, key, reasonText, token, auditToUndo,
                                        RendersReplacement: rendersReplacement) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Undone(caseId, undone);
                            case "create_audit":
                                CreateAuditResult audit;
                                try
                                {
                                    audit = await createAudit.ExecuteAsync(
                                        new(caseId, expectedVersion, actor, key, token,
                                            RendersReplacement: rendersReplacement) { CallerRequestHash = callerRequestHash },
                                        cancellationToken);
                                }
                                catch (AuditCreationException refusal)
                                {
                                    // Core's refusal names why, as the Case page shows it.
                                    throw new McpException(refusal.Message);
                                }
                                return Audited(caseId, audit);
                            case "vehicle_lookup":
                                var lookup = await requestVehicleLookup.ExecuteAsync(
                                    new(caseId, expectedVersion, lookupRegistration, actor, key, token) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None with { VehicleLookupWorkItemId = lookup.WorkItemId };
                            case "vehicle_history_check":
                                VehicleHistoryCheckOutcome checkOutcome;
                                try
                                {
                                    checkOutcome = await runVehicleHistoryCheck.ExecuteAsync(
                                        new(caseId, expectedVersion, actor, key, token, lookupRegistration) { CallerRequestHash = callerRequestHash },
                                        cancellationToken);
                                }
                                catch (VehicleHistoryCheckUnavailableException)
                                {
                                    throw new McpException(CaseWorkspaceLabels.Vehicle.ExperianCheckUnavailable);
                                }
                                return Created.None with
                                {
                                    VehicleHistoryCheck = checkOutcome == VehicleHistoryCheckOutcome.NotFound
                                        ? "not_found"
                                        : HistoryRecorded,
                                };
                            default:
                                // The attempt time is the server's, as the staff
                                // Tasks page records it: a chase is recorded as
                                // it is asserted.
                                await recordManualChase.ExecuteAsync(
                                    new(caseId, expectedVersion, token, actor, key, chaseChannel!, chaseRecipient!,
                                        timeProvider.GetUtcNow(), chaseOutcome!, chaseNote) { CallerRequestHash = callerRequestHash },
                                    cancellationToken);
                                return Created.None;
                        }
                    },
                    cancellationToken);
                var workflow = await workflowQueries.GetAsync(caseId, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                return new CaseActionToolResult(
                    caseId,
                    verb,
                    created.CommittedVersion ?? workflow.Version,
                    (created.CommittedState ?? workflow.State).ToString(),
                    workflow.HasOpenQuery,
                    created.ReplacementCaseId,
                    created.ReplacementReference,
                    created.AuditWorkId,
                    created.AuditReference,
                    created.VehicleLookupWorkItemId,
                    created.VehicleHistoryCheck,
                    created.PrimaryReport,
                    created.PrimaryReportResult,
                    created.PrimaryReportDocuments,
                    key,
                    replayed is not null);
            },
            cancellationToken);
    }

    /// <summary>
    /// What an identical call already completed, read from the record its owner keeps, or null when
    /// the act is still to run; a different request under the key is refused.
    /// </summary>
    private async Task<Created?> FindReplayAsync(
        Guid caseId, string key, ActionActor actor, string callerRequestHash, string verb,
        CaseReopenDestination? reopenTo, CancellationToken cancellationToken)
    {
        switch (verb)
        {
            case "create_linked_replacement":
                return await createLinkedReplacement.FindReplayAsync(caseId, key, actor, callerRequestHash, cancellationToken)
                    is { } replacement ? Created.Replacement(replacement) : null;
            case "create_audit":
                return await createAudit.FindReplayAsync(caseId, key, actor, callerRequestHash, cancellationToken)
                    is { } audit ? Audited(caseId, audit) : null;
            case "undo_audit":
                return await undoAudit.FindReplayAsync(caseId, key, actor, callerRequestHash, cancellationToken)
                    is { } undone ? Undone(caseId, undone) : null;
            case "vehicle_lookup":
                return await requestVehicleLookup.FindReplayAsync(caseId, key, actor, callerRequestHash, cancellationToken)
                    is { } lookup ? Created.None with { VehicleLookupWorkItemId = lookup.WorkItemId } : null;
            case "vehicle_history_check":
                try
                {
                    return await runVehicleHistoryCheck.FindReplayAsync(caseId, key, actor, callerRequestHash, cancellationToken)
                        ? Created.None with { VehicleHistoryCheck = HistoryRecorded } : null;
                }
                catch (VehicleHistoryCheckUnavailableException)
                {
                    throw new McpException(CaseWorkspaceLabels.Vehicle.ExperianCheckUnavailable);
                }
            default:
                return await findReplay.ExecuteAsync(caseId, key, actor, callerRequestHash, verb, reopenTo, cancellationToken)
                    ? Created.None : null;
        }
    }

    private Created Audited(Guid caseId, CreateAuditResult audit) => WithPrimaryReport(
        Created.None with { AuditWorkId = audit.AuditWorkId, AuditReference = audit.AuditReference },
        caseId,
        audit,
        CaseLifecycleState.ReportPreparation);

    private Created Undone(Guid caseId, UndoAuditResult undone) =>
        WithPrimaryReport(Created.None, caseId, undone, undone.State);

    /// <summary>What Create audit or Undo audit did to the first report, with each fault logged.</summary>
    private Created WithPrimaryReport(
        Created created, Guid caseId, AuditPrimaryReportResult result, CaseLifecycleState committedState)
    {
        if (result.PressFailure is { } pressFailure) LogReplacementFailure(logger, caseId, pressFailure);
        foreach (var document in result.ReplacementDocuments)
            if (document.Failure is { } failure) LogReplacementFailure(logger, caseId, failure);
        return created with
        {
            // The Case may have moved on since a retried act, even to another Audit.
            CommittedVersion = result.CommittedVersion,
            CommittedState = committedState,
            PrimaryReport = result.Intent.ToString().ToLowerInvariant(),
            PrimaryReportResult = result.PressFailure is not null ? AutomationMcpErrors.FaultSentence
                : result.ReplacementDocuments
                    .FirstOrDefault(document => document.Kind == Pegasus.Core.Reports.CaseReportArtifactKind.AssessmentReport)
                    ?.Filing?.ToString(),
            PrimaryReportDocuments = result.ReplacementDocuments.Select(document => new AuditReplacementToolDocument(
                document.Kind.ToString(), document.Outcome?.ToString(), document.GenerationId,
                document.Reasons.Select(reason => new ReportReadinessToolItem(reason.Requirement,
                    reason.Source, reason.WhyOutstanding, reason.HowToResolve)).ToArray(),
                document.Filing?.ToString(), document.FailureMessage ?? (document.Failure is not null
                    ? AutomationMcpErrors.FaultSentence : document.FailureCode))).ToArray()
        };
    }

    private static CaseClosureOutcome ParseClosureOutcome(string? value) =>
        AutomationMcpErrors.ParseName<CaseClosureOutcome>(
            value,
            "The close action needs outcome, one of: " + nameof(CaseClosureOutcome.PrincipalCancelled) + ", " + nameof(CaseClosureOutcome.CollisionEngineersRejected) + ".");

    private static CaseReopenDestination ParseReopenDestination(string? value) =>
        AutomationMcpErrors.ParseName<CaseReopenDestination>(
            value,
            "The reopen action needs destination, one of: " + string.Join(", ", Enum.GetNames<CaseReopenDestination>()) + ".");

    /// <summary>What an act created, beyond the Case's own new version and state.</summary>
    private sealed record Created(
        Guid? ReplacementCaseId,
        string? ReplacementReference,
        Guid? AuditWorkId,
        string? AuditReference,
        Guid? VehicleLookupWorkItemId,
        string? VehicleHistoryCheck,
        string? PrimaryReport,
        string? PrimaryReportResult,
        IReadOnlyList<AuditReplacementToolDocument>? PrimaryReportDocuments,
        long? CommittedVersion = null,
        CaseLifecycleState? CommittedState = null)
    {
        public static readonly Created None = new(null, null, null, null, null, null, null, null, null);

        public static Created Replacement(CaseAcceptanceOutcome replacement) => None with
        {
            ReplacementCaseId = replacement.Identity.CaseId,
            ReplacementReference = replacement.Identity.Reference,
        };
    }
}
