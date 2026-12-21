using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal record CaseSummaryToolItem(
    Guid CaseId,
    string Reference,
    string? AuditReference,
    string CaseType,
    string Principal,
    [property: Description("The Case's lifecycle stage; null for a Triage Case, which has no Case stage and is read by triageState.")] string? State,
    Guid? EngineerId,
    string? Registration,
    string? Claimant,
    string? ClaimNumber,
    DateTimeOffset ReceivedAtUtc,
    string Origin,
    [property: Description("Whether the Case holds an open query (operator, 11 October 2026); such a Case reads as the Query stage.")] bool HasOpenQuery = false,
    [property: Description("Whether the Case is archived: it takes no WhatsApp link and no new work.")] bool Archived = false,
    [property: Description("Whether the row is a Triage Case: it has a Triage state (triageState) and no Case stage, and caseId is the id pegasus_triage_get takes as caseId.")] bool IsTriage = false,
    [property: Description("A Triage Case's Triage state (Open, AwaitingInformation, FindingRecorded, Completed or Cancelled); null for every other Case.")] string? TriageState = null);

/// <summary>
/// A search row: the Case's summary and its urgency mark, which
/// <c>pegasus_case_get</c>'s summary does not carry.
/// </summary>
internal sealed record CaseSearchToolItem : CaseSummaryToolItem
{
    public CaseSearchToolItem(CaseSummaryToolItem summary, bool isUrgent)
        : base(summary) => IsUrgent = isUrgent;

    // Written after the summary's own properties, as the classifier's wire
    // fixture pins the row.
    [Description("Whether the Case is marked urgent.")]
    [JsonPropertyOrder(1)]
    public bool IsUrgent { get; init; }
}

internal sealed record CaseSearchToolResult(
    IReadOnlyList<CaseSearchToolItem> Items,
    string? NextCursor,
    int Limit,
    string CorrelationId);

internal sealed record CaseEditLeaseToolSnapshot(
    string Holder,
    DateTimeOffset ExpiresAtUtc);

internal sealed record CaseDocumentToolItem(
    Guid OccurrenceId,
    Guid VersionId,
    string FileName,
    string MediaType,
    long ContentLength,
    string SemanticRole,
    string Source,
    DateTimeOffset RecordedAtUtc,
    bool IsCurrent,
    bool IsLogicallyRemoved);

internal sealed record CaseHistoryToolItem(
    string EventType,
    string Actor,
    string ActorKind,
    DateTimeOffset OccurredAtUtc,
    string? Reason,
    long BeforeVersion,
    long AfterVersion);

internal sealed record CaseClaimSourceToolItem(
    [property: Description("The directory Claim source record the Case copies, as pegasus_case_update_details claimSourceId names it.")] Guid? ClaimSourceId,
    string? Name,
    [property: Description("The contact for this Case: the Case's own where one was set, otherwise the record's.")] string? ContactName,
    string? ContactTelephone,
    string? ContactEmail);

internal sealed record CaseRepairerToolItem(
    [property: Description("The directory Repairer the Case is linked to, as pegasus_case_update_details repairerDirectoryId names it; null when the repairer is typed and not linked.")] Guid? DirectoryOrganizationId,
    string? Name,
    string? Address);

internal sealed record CaseHoldsToolItem(
    [property: Description("Everything the Case is missing, in asking order, each by the name staff see: for example Document storage failed, Vehicle mileage or Images. Which instruction items and images are asked for is its Principal's workflow profile's to say. Empty when nothing is.")] IReadOnlyList<string> MissingRequirements,
    [property: Description("The Case's document storage failed, which holds it Not ready until pegasus_document_action retry_custody confirms it.")] bool DocumentStorageFailed,
    [property: Description("An Audit's original report is not on the Case yet. It holds nothing.")] bool OriginalReportMissing);

internal sealed record CaseGetDetailsToolItem(
    string? ClaimantName,
    string? ClaimantContactNumber,
    string? ClaimantAddress,
    string? ClaimNumber,
    DateOnly? IncidentDate,
    string? AccidentCircumstances,
    bool? VatStatus,
    Guid? ClaimSourceId,
    string? ClaimSourceContactName,
    string? ClaimSourceContactTelephone,
    string? ClaimSourceContactEmail,
    string? ClaimSourceNotes,
    string? PrincipalNotes,
    DateOnly? DueBy,
    string? RepairerName,
    string? RepairerAddress,
    Guid? RepairerDirectoryId,
    string? VehicleRegistration,
    string? VehicleMake,
    string? VehicleModel,
    string? VehicleYear,
    long? VehicleMileage,
    string? VehicleMileageUnit,
    string? InspectionAddress,
    string? StorageLocation,
    DateOnly? InspectionDate,
    DateOnly? InspectionDeadline,
    Guid? SignOffEngineerId,
    [property: Description("The day the Case was received, Europe/London; pegasus_case_update_details receivedDate changes it, but not on the earlier report's work once the Case has its Audit.")] DateOnly ReceivedDate,
    [property: Description("Whether the claimant's vehicle is in hire: Yes, No or NotTold when it was never set or was cleared; pegasus_case_update_details inHire sets it.")] string InHire);

internal sealed record CaseMileageSourceToolItem(
    [property: Description("The identifier pegasus_case_update_details mileageSourceId takes.")] Guid SourceId,
    string? Source,
    string? FileName,
    long Value,
    string Unit,
    string Qualifier,
    bool FailedMotCheck,
    [property: Description("The Case mileage came from this figure.")] bool Current);

internal sealed record CaseGetToolResult(
    CaseSummaryToolItem Summary,
    long CaseVersion,
    [property: Description("The Case's Claim source, which the report sending rules read; null when the Case records none.")] CaseClaimSourceToolItem? ClaimSource,
    [property: Description("The Case's Repairer, linked or typed; null when the Case records none.")] CaseRepairerToolItem? Repairer,
    [property: Description("What still holds the Case from being ready, as the Not ready queue and the Case's Next action name it.")] CaseHoldsToolItem Holds,
    CaseEditLeaseToolSnapshot? ActiveEditLease,
    IReadOnlyList<CaseDocumentToolItem> Documents,
    string? NextDocumentCursor,
    IReadOnlyList<CaseHistoryToolItem> RecentHistory,
    string? NextHistoryCursor,
    string CorrelationId)
{
    [Description("The current Case details accepted by pegasus_case_update_details.")]
    public required CaseGetDetailsToolItem Details { get; init; }

    [Description("The current further Audit for pegasus_case_action undo_audit.")]
    public Guid? AuditWorkId { get; init; }

    [Description("The figures kept for the Case's car that pegasus_case_update_details mileageSourceId can pick, as the Case page's Mileage source list offers them; null unless the caller holds the Case's edit lease.")]
    public IReadOnlyList<CaseMileageSourceToolItem>? MileageSources { get; init; }

    [Description("What a standalone Audit works from: OriginalEngineerReport, or GarageAuthorisationAndInvoice, which waits for the garage's estimate, the Engineer's authorisation of the garage and the repairer's invoice, and is never missing an original report. Every other Case type reads OriginalEngineerReport.")]
    public string AuditWorkflow { get; init; } = nameof(AuditWorkflowKind.OriginalEngineerReport);

    [Description("When the garage was marked authorised on a Garage authorisation and invoice Audit (pegasus_case_action authorise_garage); null until then and after undo_garage_authorisation.")]
    public DateTimeOffset? GarageAuthorisedAtUtc { get; init; }

    [Description("The third party's insurer as intake recognised it from the instruction; null when it recognised none. No tool writes it.")]
    public string? ThirdPartyInsurer { get; init; }

    [Description("The documents marked as original reports, in the order they were marked, each with its values by the field paths of pegasus_vocabulary_get originalReportFields.")]
    public required IReadOnlyList<CaseOriginalReportToolItem> OriginalReports { get; init; }
}

internal sealed record CaseOriginalReportToolItem(
    Guid OccurrenceId,
    string FileName,
    [property: Description("How Pegasus's reading of it ended: Read, NotRecognised, AwaitingOcr or Unreadable; null while it is still to be read.")] string? ReadState,
    IReadOnlyDictionary<string, string> Values,
    [property: Description("The valuation adjustments it printed, in print order, each with its printed label.")] IReadOnlyList<OriginalReportAdjustment> Adjustments);

/// <summary>
/// Who the connection acts as: every other tool acts as this actor and
/// records its work under it.
/// </summary>
internal sealed record SessionToolResult(
    [property: Description("Staff for a member of staff, through their connector or signed in from Pegasus Desktop; Automation for the Automation Actor.")] string ActorKind,
    [property: Description("The member of staff's identifier, as the assign actions and pegasus_vocabulary_get name staff; null for the Automation Actor.")] Guid? StaffId,
    [property: Description("The member of staff's Pegasus username; null for the Automation Actor.")] string? UserName,
    [property: Description("The member of staff's role: Administrator, Engineer or User; null for the Automation Actor.")] string? Role,
    [property: Description("The scopes this token holds; tools/list holds only their tools.")] IReadOnlyList<string> Scopes,
    string CorrelationId);

/// <summary>
/// Case reads: thin adapters over the same Core case queries the
/// staff Web UI calls, guarded by the automation.cases scope, with the read
/// of who the connection acts as. Case writes live with the record they
/// change; the explicit edit lease for multi-step work is
/// <see cref="EditLeaseMcpTools"/>.
/// </summary>
[McpServerToolType]
internal sealed class CaseMcpTools(
    IGetCaseHeader getCaseHeader,
    SearchCasesByCursor searchCases,
    IGetCaseEditBasis getCaseEditBasis,
    ICaseDataQueries caseDataQueries,
    IListCaseDocumentsByCursor listDocuments,
    IListCaseHistoryByCursor listHistory,
    IMarkedOriginalReportQueries originalReports,
    Pegasus.Core.Identity.IStaffAccountQueries staffAccounts,
    AutomationActorResolver resolver,
    AutomationMcpAuditor auditor)
{
    [McpServerTool(
        Name = "pegasus_session_get",
        Title = "Get session",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Returns who this connection acts as: the actor kind, and for a member of staff, through their connector or signed in from Pegasus Desktop, their staff identifier, username and role, with the scopes the token holds. Every other tool acts as this actor, with this actor's rights, and records its work under it. It reads nothing else and writes nothing.")]
    public async Task<SessionToolResult> GetSessionAsync(CancellationToken cancellationToken = default)
    {
        var context = await resolver.RequireAsync("pegasus_session_get", cancellationToken);

        // A read of the connection itself: no record is touched, so only a
        // refusal is history.
        return await auditor.RecordDenialAsync(
            context,
            "pegasus_session_get",
            "session",
            null,
            () => AutomationMcpErrors.ExecuteAsync(context, async () =>
            {
                var actor = context.Actor;
                if (!context.IsStaff || !Guid.TryParse(actor.SubjectId, out var staffId))
                {
                    return new SessionToolResult(
                        actor.Kind.ToString(), null, null, null, context.Scopes, context.TraceIdentifier);
                }

                var names = await staffAccounts.GetNamesAsync([staffId], cancellationToken);
                return new SessionToolResult(
                    actor.Kind.ToString(),
                    staffId,
                    names.GetValueOrDefault(staffId),
                    actor.Roles.Single().ToString(),
                    context.Scopes,
                    context.TraceIdentifier);
            }),
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_case_search",
        Title = "Search cases",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Searches Cases as the Cases page and Search do: by text, reference, registration, claimant, claim number and Principal, and by the page's filters: Case stage (Not ready, Review, With Engineer, Report sent, Query, Held or Closed), urgent only, Engineer or Unassigned, Received date or Received from and to, Origin, and the order of the list. Triage Cases, in any Triage state, are listed only with includeTriage and the Received files grant: a t. reference finds one, and its caseId opens it with pegasus_triage_get. A Triage Case has no Case stage, so a state filter leaves Triage Cases out. Returns a bounded page and an opaque continuation cursor. " + AutomationToolText.ReceivedFilesDiscovery)]
    public async Task<CaseSearchToolResult> SearchAsync(
        [Description("Free text, as the Search page's Case or reference box takes it: part of a Case reference, Audit reference, registration (ignoring spaces and hyphens), claimant or claim number, a whole Principal code or an Engineer's account id. It does not match a Case's state or where it came from.")] string? query = null,
        [Description("Exact or partial case reference filter.")] string? caseReference = null,
        [Description("Vehicle registration filter.")] string? registration = null,
        [Description("Claimant name filter.")] string? claimant = null,
        [Description("Claim number filter.")] string? claimNumber = null,
        [Description("Principal code filter.")] string? principal = null,
        [Description("Lifecycle state filter, one name: NotReady, Held, Review, ReportPreparation (With Engineer), ReportSent, PrincipalCancelled, CollisionEngineersRejected, CreatedInError or SourceEmailUnlinked. Triage Cases have no Case stage, so a state filter leaves them out.")] string? state = null,
        [Description("Also list Triage Cases (any Triage state), as the Cases page's Search does; needs the Received files grant. A cursor belongs to the filters it was returned for.")] bool includeTriage = false,
        [Description("The Cases page's stage filter, one name: NotReady, Review, ReportPreparation (With Engineer), ReportSent (no open query), Query (any open Case with an open query), Held or Closed (every closed disposition). Not with state. A Triage Case has no stage, so it is left out.")] string? stage = null,
        [Description("Only the Cases marked urgent.")] bool urgentOnly = false,
        [Description("Only the Cases assigned to this Engineer, from pegasus_vocabulary_get staff; with unassigned, those and the Cases with none.")] Guid? engineerId = null,
        [Description("Only the Cases with no Engineer assigned; with engineerId, that Engineer's too.")] bool unassigned = false,
        [Description("Only the Cases received on this day, yyyy-MM-dd (UK time).")] string? receivedDate = null,
        [Description("Only the Cases received on or after this day, yyyy-MM-dd (UK time).")] string? fromDate = null,
        [Description("Only the Cases received on or before this day, yyyy-MM-dd (UK time).")] string? toDate = null,
        [Description("The Search page's Origin box: the Case's origin, written exactly as items[].origin shows it.")] string? origin = null,
        [Description("The order: ReceivedDesc (the default), ReceivedAsc, ReferenceAsc, ReferenceDesc, RegistrationAsc, RegistrationDesc, ClaimantAsc, ClaimantDesc, PrincipalAsc or PrincipalDesc. A cursor belongs to the order it was returned for.")] string? sort = null,
        [Description(AutomationToolText.Cursor)] string? cursor = null,
        [Description(AutomationToolText.PageSize)] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_case_search",
            "case-search",
            async context =>
            {
                CaseLifecycleState? stateFilter = string.IsNullOrWhiteSpace(state)
                    ? null
                    : AutomationMcpErrors.ParseName<CaseLifecycleState>(
                        state,
                        "The lifecycle-state filter is not recognized: NotReady, Held, Review, ReportPreparation, ReportSent, PrincipalCancelled, CollisionEngineersRejected, CreatedInError or SourceEmailUnlinked.");

                CaseStageFilterOption? stageOption = null;
                if (!string.IsNullOrWhiteSpace(stage))
                {
                    if (stateFilter is not null)
                    {
                        throw new McpException("Give state or stage, not both.");
                    }

                    stageOption = CaseStageFilters.Find(stage)
                        ?? throw new McpException("The stage filter is not recognized: NotReady, Review, ReportPreparation, ReportSent, Query, Held or Closed.");
                }

                const string DateRefusal = "receivedDate, fromDate and toDate are dates written yyyy-MM-dd.";
                var parsedReceivedDate = AutomationMcpErrors.OptionalDate(receivedDate, DateRefusal);
                var parsedFromDate = AutomationMcpErrors.OptionalDate(fromDate, DateRefusal);
                var parsedToDate = AutomationMcpErrors.OptionalDate(toDate, DateRefusal);
                const string SortRefusal = "The sort is not recognized: ReceivedDesc, ReceivedAsc, ReferenceAsc, ReferenceDesc, RegistrationAsc, RegistrationDesc, ClaimantAsc, ClaimantDesc, PrincipalAsc or PrincipalDesc.";
                var order = string.IsNullOrWhiteSpace(sort)
                    ? CaseSearchOrder.ReceivedDesc
                    : AutomationMcpErrors.ParseName<CaseSearchOrder>(sort, SortRefusal);
                if (order > CaseSearchOrder.PrincipalDesc)
                {
                    throw new McpException(SortRefusal);
                }

                var effectiveLimit = CursorPaging.NormalizeLimit(limit);
                if (includeTriage && !context.Scopes.Contains(AutomationMcp.IntakeScope, StringComparer.Ordinal))
                {
                    throw new McpException("includeTriage needs the Received files grant (automation.intake).");
                }

                var result = await searchCases.ExecuteAsync(
                    new(
                        context.Actor,
                        new CaseSearchFilters(
                            CaseReference: caseReference,
                            Registration: registration,
                            Claimant: claimant,
                            ClaimNumber: claimNumber,
                            Principal: principal,
                            States: stageOption is not null
                                ? stageOption.States
                                : stateFilter is { } stateValue ? [stateValue] : null,
                            EngineerId: engineerId,
                            ReceivedDate: parsedReceivedDate,
                            FromDate: parsedFromDate,
                            ToDate: parsedToDate,
                            Origin: origin,
                            Query: query,
                            IncludeTriage: includeTriage,
                            HasOpenQuery: stageOption?.HasOpenQuery,
                            Unassigned: unassigned,
                            UrgentOnly: urgentOnly),
                        order,
                        Cursor: cursor,
                        Limit: effectiveLimit),
                    cancellationToken);
                return new CaseSearchToolResult(
                    result.Items.Select(Map).ToArray(),
                    result.NextCursor,
                    effectiveLimit,
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_case_get",
        Title = "Get case",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Returns one case as a bounded projection: its summary and version, its Claim source and Repairer, the third party's insurer, its documents marked as original reports with their values, what still holds it from being ready, its current details (Received date and In hire among them), mileageSources (to the holder of the Case's edit lease only: the figures pegasus_case_update_details mileageSourceId can pick), and independently paged document inventory and history. Document content is retrieved with pegasus_document_download, or with pegasus_document_download_batch for 1 to 25 documents in one call. " + AutomationToolText.ReceivedFilesDiscovery)]
    public async Task<CaseGetToolResult> GetAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("Opaque document cursor returned by the previous response.")] string? documentCursor = null,
        [Description("Opaque history cursor returned by the previous response.")] string? historyCursor = null,
        [Description("Maximum documents and history entries per page, 1 to 100; omit for 50.")] int? limit = null,
        [Description(AutomationCaseWork.WorkDescription)] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_case_get",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var (selector, _) = await AutomationCaseWork.ReadWorkAsync(
                    getCaseHeader, caseId, context.Actor, work, cancellationToken);
                // The frame and data are the Case save's own read; the
                // marked original reports are their own. Each opens its own
                // context, so they run side by side.
                var basisRead = getCaseEditBasis.ExecuteAsync(
                    new(caseId, context.Actor, selector), cancellationToken);
                var originalReportsRead = originalReports.ListAsync(caseId, cancellationToken);
                await Task.WhenAll(basisRead, originalReportsRead);
                var header = await basisRead
                    ?? throw new McpException("The case was not found.");
                var data = header.Data;
                var readiness = data.Completeness.RequiredEvaluation;
                var claimSource = data.Workspace?.ClaimSource;
                var repairerName = Accepted(data.Inspection.RepairerName);
                var repairerAddress = Accepted(data.Inspection.RepairerAddress);
                var repairerLink = data.Workspace?.Repairer?.DirectoryOrganizationId;
                var effectiveLimit = CursorPaging.NormalizeLimit(limit);
                // The page lists these figures only in the edit session of
                // the lease holder, so no one else reads them.
                var mileageSources = header.Frame.ActiveEditLease is { } holding
                    && CaseEditAuthority.IsHolder(holding.HolderKind, holding.Holder, context.Actor)
                        ? (await caseDataQueries.GetMileageSourcesAsync(caseId, selector, cancellationToken))
                            .Select(line => new CaseMileageSourceToolItem(
                                line.CandidateId,
                                CaseWorkspaceLabels.Vehicle.MileageSourceWord(line.Source),
                                line.FileName,
                                line.Value,
                                CaseWorkspaceLabels.Vehicle.MileageUnitWord(line.Unit),
                                line.Qualifier.ToString(),
                                line.FailedMotCheck,
                                line.Current))
                            .ToArray()
                        : null;
                var documentPage = await listDocuments.ExecuteAsync(
                    new(context.Actor, caseId, documentCursor, effectiveLimit), cancellationToken);
                var historyPage = await listHistory.ExecuteAsync(
                    new(context.Actor, caseId, historyCursor, effectiveLimit), cancellationToken);
                var documents = documentPage.Items
                    .Select(document =>
                    {
                        var occurrence = document.Occurrence;
                        var version = document.Version;
                        return new CaseDocumentToolItem(
                            occurrence.Id,
                            version.Id,
                            version.FileName,
                            version.MediaType,
                            version.ContentLength,
                            occurrence.SemanticRole.ToString(),
                            occurrence.Source.ToString(),
                            occurrence.RecordedAtUtc,
                            version.IsCurrent,
                            version.IsLogicallyRemoved);
                    })
                    .ToArray();
                var history = historyPage.Items
                    .Select(entry => new CaseHistoryToolItem(
                        entry.EventType,
                        entry.Actor,
                        entry.ActorKind,
                        entry.OccurredAtUtc,
                        entry.Reason,
                        entry.BeforeVersion,
                        entry.AfterVersion))
                    .ToArray();
                return new CaseGetToolResult(
                    MapSummary(header.Summary),
                    header.Workflow.Version,
                    claimSource is null
                        ? null
                        : new(
                            claimSource.ClaimSourceId,
                            claimSource.Name,
                            claimSource.EffectiveContactName,
                            claimSource.EffectiveContactTelephone,
                            claimSource.EffectiveContactEmailAddress),
                    repairerLink is null && repairerName is null && repairerAddress is null
                        ? null
                        : new(repairerLink, repairerName, repairerAddress),
                    new(
                        [.. readiness.Missing.Select(item => item.Name)],
                        readiness.Lacks(CaseReadinessItemKey.DocumentStorage),
                        readiness.Lacks(CaseReadinessItemKey.OriginalReport)),
                    header.Frame.ActiveEditLease is { } lease
                        ? new(lease.Holder, lease.ExpiresAtUtc)
                        : null,
                    documents,
                    documentPage.NextCursor,
                    history,
                    historyPage.NextCursor,
                    context.TraceIdentifier)
                {
                    AuditWorkId = header.Frame.Works?.Audit?.Id,
                    AuditWorkflow = header.Workflow.AuditWorkflow.ToString(),
                    GarageAuthorisedAtUtc = header.Workflow.GarageAuthorisedAtUtc,
                    ThirdPartyInsurer = Accepted(data.Claim.ThirdPartyInsurer),
                    OriginalReports =
                    [
                        .. (await originalReportsRead).Select(report => new CaseOriginalReportToolItem(
                            report.OccurrenceId,
                            report.FileName,
                            report.ReadState?.ToString(),
                            report.Values,
                            report.Adjustments))
                    ],
                    Details = new(
                        Accepted(data.Claimant.Name),
                        Accepted(data.Claimant.ContactNumber),
                        Accepted(data.Claimant.Address),
                        Accepted(data.Claim.Number),
                        Accepted(data.Accident.IncidentDate),
                        Accepted(data.Accident.Circumstances),
                        Accepted(data.Instruction.VatStatus),
                        claimSource?.ClaimSourceId,
                        claimSource?.EffectiveContactName,
                        claimSource?.EffectiveContactTelephone,
                        claimSource?.EffectiveContactEmailAddress,
                        data.Workspace?.ClaimSourceNotes,
                        data.Workspace?.PrincipalNotes,
                        header.Workflow.DueWork?.DueBy ?? Accepted(data.Inspection.Deadline),
                        repairerName,
                        repairerAddress,
                        repairerLink,
                        Accepted(data.Vehicle.Registration),
                        Accepted(data.Vehicle.Make),
                        Accepted(data.Vehicle.Model),
                        Accepted(data.Vehicle.Year),
                        Accepted(data.Vehicle.Mileage),
                        // A reading with no stated unit is in miles.
                        CaseOdometer.UnitOf(Accepted(data.Vehicle.Mileage), Accepted(data.Vehicle.MileageUnit)),
                        Accepted(data.Inspection.Address),
                        Accepted(data.Inspection.StorageLocation),
                        Accepted(data.Inspection.InspectionDate),
                        Accepted(data.Inspection.Deadline),
                        header.Workflow.SignOffEngineerId,
                        data.Instruction.ReceivedDate,
                        CaseInHire.Of(data.Workspace?.InHire)),
                    MileageSources = mileageSources
                };
            },
            cancellationToken);
    }

    private static string? Accepted(CaseField<string>? field) =>
        (field?.Confirmed ?? field?.Fact)?.Value;

    private static T? Accepted<T>(CaseField<T>? field) where T : struct =>
        (field?.Confirmed ?? field?.Fact)?.Value;

    internal static CaseSearchToolItem Map(CaseSearchItem item) => new(MapSummary(item), item.IsUrgent);

    private static CaseSummaryToolItem MapSummary(CaseSearchItem item) => new(
        item.CaseId,
        item.Reference,
        item.AuditReference,
        item.CaseType.ToString(),
        item.Principal,
        item.CaseType == CaseType.Triage ? null : item.State.ToString(),
        item.EngineerId,
        item.Registration,
        item.Claimant,
        item.ClaimNumber,
        item.ReceivedAtUtc,
        item.Origin,
        item.HasOpenQuery,
        item.Archived,
        item.CaseType == CaseType.Triage,
        item.TriageState?.ToString());
}
