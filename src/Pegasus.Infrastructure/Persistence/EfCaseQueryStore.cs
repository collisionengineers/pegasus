using System.Data;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core;
using Pegasus.Core.Actors;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfCaseQueryStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : ICaseQueryStore, ICaseKindQueries, ICaseCircumstancesQueries, ICaseDocumentQueries, INotReadyCaseQueries, IAvailableReportSentEvidenceQueries
{
    private const string LastStaffUpdateSelection =
            "SELECT TOP (1) e.EventType, e.Reason, e.OccurredAtUtc "
            + "FROM dbo.CaseWorkflowEvents AS e WHERE e.CaseId = page.CaseId AND ("
            + "(e.EventType = N'operator_note' AND e.ActorKind = N'Staff') OR "
            + "e.EventType IN (N'manual_case_created', N'case_created_as_replacement', "
            + "N'case_held', N'case_hold_released', N'case_returned_to_review', "
            + "N'case_returned_to_engineer', N'case_reopened_NotReady', N'case_reopened_Review', "
            + "N'case_reopened_ReportPreparation', N'case_reopened_ReportSent', N'garage_authorised', "
            + "N'garage_estimate_completed_requirements', N'case_closed_PrincipalCancelled', "
            + "N'case_closed_CollisionEngineersRejected', N'case_created_in_error_replaced') OR "
            + "(e.EventType = N'state_ReportPreparation' AND ("
            + "e.Reason COLLATE Latin1_General_100_BIN2 LIKE N'Assigned to %' OR "
            + "e.Reason COLLATE Latin1_General_100_BIN2 LIKE N'Taken by %' OR "
            + "(e.Reason COLLATE Latin1_General_100_BIN2 = N'Set to Unassigned' "
            + "AND DATALENGTH(e.Reason) = DATALENGTH(N'Set to Unassigned'))))) "
            + "ORDER BY e.OccurredAtUtc DESC, e.AfterVersion DESC, e.Id DESC";

    public async Task<IReadOnlyDictionary<Guid, CaseLastUpdate>> GetLastStaffUpdatesAsync(
        IReadOnlyCollection<Guid> caseIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseIds);
        if (caseIds.Count == 0) { return new Dictionary<Guid, CaseLastUpdate>(); }
        var ids = JsonSerializer.Serialize(caseIds.Distinct());
        const string sql =
            "SELECT page.CaseId, latest.EventType, latest.Reason, latest.OccurredAtUtc "
            + "FROM OPENJSON(@ids) WITH (CaseId uniqueidentifier '$') AS page "
            + "CROSS APPLY (" + LastStaffUpdateSelection + ") AS latest";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var idsParameter = new SqlParameter("@ids", SqlDbType.NVarChar, -1) { Value = ids };
        var rows = await context.Database.SqlQueryRaw<LastStaffUpdateRow>(sql, idsParameter)
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(row => row.CaseId,
            row => new CaseLastUpdate(row.EventType!, row.Reason, row.OccurredAtUtc!.Value));
    }

    private static IQueryable<LastStaffUpdateRow> LastUpdateRows(PegasusDbContext context)
    {
        const string sql =
            "SELECT page.CaseId, latest.EventType, latest.Reason, latest.OccurredAtUtc "
            + "FROM dbo.CaseWorkflows AS page "
            + "OUTER APPLY (" + LastStaffUpdateSelection + ") AS latest";
        return context.Database.SqlQueryRaw<LastStaffUpdateRow>(sql);
    }

    private sealed class LastStaffUpdateRow
    {
        public Guid CaseId { get; set; }
        public string? EventType { get; set; }
        public string? Reason { get; set; }
        public DateTimeOffset? OccurredAtUtc { get; set; }
    }

    /// <inheritdoc />
    async Task<IReadOnlyList<CaseDocument>> ICaseDocumentQueries.ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadDocumentsAsync(context, caseId, cancellationToken);
    }

    /// <inheritdoc />
    async Task<bool> ICaseDocumentQueries.HasCurrentAuditReportAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await EfDocumentCustodyStore.CurrentAuditReports(context, caseId).AnyAsync(cancellationToken);
    }

    /// <inheritdoc />
    async Task<IReadOnlyDictionary<Guid, NotReadyCaseBlockers>> INotReadyCaseQueries.GetBlockersAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseIds);
        if (caseIds.Count == 0)
        {
            return new Dictionary<Guid, NotReadyCaseBlockers>();
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var ids = caseIds.Distinct().ToArray();
        // Keep the queue and Search on one batched read of the Case's own
        // accepted fields. A confirmed clear takes precedence over a fact.
        var requiredFields = InstructionDraftFields.All.Where(field => field.Required)
            .Select(field => field.CaseDataFieldName).ToArray();
        var estimates = CaseGarage.Confirmed(context, DocumentSemanticRole.ExternalEstimate);
        var rows = await context.Set<CaseEntity>()
            .AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .Select(item => new
            {
                item.Id,
                item.Type,
                item.AuditWorkflow,
                item.CustodyState,
                item.StandaloneAuditEvidenceId,
                ExternalEstimateFiled = estimates.Any(estimate => estimate.CaseId == item.Id),
                item.Principal.ReferenceScheme,
                Recorded = context.CaseDataFields
                    .Where(field => field.WorkId == item.Id && requiredFields.Contains(field.FieldName)
                        && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                        && field.Value != CaseDataFieldValues.ClearedValue
                        && !context.CaseDataFields.Any(clear => clear.WorkId == field.WorkId
                            && clear.FieldName == field.FieldName && clear.ValueKind == CaseDataCodes.Confirmed
                            && clear.Value == CaseDataFieldValues.ClearedValue))
                    .Select(field => field.FieldName).ToList(),
                HasCurrentAuditReport = context.Set<DocumentOccurrenceEntity>().Any(occurrence =>
                    occurrence.CaseId == item.Id
                    && occurrence.SemanticRole == DocumentSemanticRole.AuditReport
                    && context.Set<DocumentVersionEntity>().Any(version =>
                        version.Id == occurrence.VersionId
                        && version.IsCurrent
                        && !version.IsLogicallyRemoved))
            })
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(
            item => item.Id,
            item =>
            {
                var caseType = CaseTypeCodes.Parse(item.Type);
                var auditWorkflow = PrincipalAuditWorkflowPolicy.Parse(item.AuditWorkflow);
                return new NotReadyCaseBlockers(
                    ParseCustodyState(item.CustodyState) == CaseCustodyState.Failed,
                    // Every Case asked about here is Not ready.
                    CaseCompletenessPolicy.VehicleGate(
                        CaseLifecycleState.NotReady,
                        item.Recorded.Contains(CaseDataFieldNames.VehicleRegistration),
                        item.Recorded.Contains(CaseDataFieldNames.VehicleMake),
                        item.Recorded.Contains(CaseDataFieldNames.VehicleModel),
                        item.Recorded.Contains(CaseDataFieldNames.VehicleMileage),
                        new CaseGarageFacts(
                            GarageAuthorisationPolicy.Applies(caseType, auditWorkflow),
                            Authorised: false,
                            Waived: false,
                            item.ExternalEstimateFiled,
                            RepairInvoiceFiled: false)),
                    OriginalReportPolicy.IsMissing(
                        caseType,
                        auditWorkflow,
                        item.StandaloneAuditEvidenceId,
                        item.HasCurrentAuditReport))
                {
                    MissingInstructionItems = InstructionDraftCompleteness.MissingCaseFieldNames(
                        field => item.Recorded.Contains(field.CaseDataFieldName),
                        item.ReferenceScheme == PrincipalReferenceSchemes.Registration)
                };
            });
    }

    /// <inheritdoc />
    async Task<CaseType?> ICaseKindQueries.GetAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var code = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.Type)
            .SingleOrDefaultAsync(cancellationToken);
        return code is null ? null : CaseTypeCodes.Parse(code);
    }

    /// <summary>
    /// One Case's accident circumstances: the value staff confirmed, else the
    /// extracted one, else the instruction draft's; none where staff
    /// emptied the box. Only the Search preview shows them, so the
    /// shared search rows leave them out.
    /// </summary>
    async Task<string?> ICaseCircumstancesQueries.GetAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from caseEntity in context.Set<CaseEntity>().AsNoTracking()
            where caseEntity.Id == caseId
            join draftCandidate in context.Set<InstructionDraftEntity>().AsNoTracking()
                on caseEntity.OriginIntakeReceiptId equals draftCandidate.IntakeReceiptId into drafts
            from draft in drafts.DefaultIfEmpty()
            join confirmedCandidate in context.CaseDataFields.AsNoTracking()
                    .Where(item => item.FieldName == CaseDataFieldNames.AccidentCircumstances
                        && item.ValueKind == CaseDataCodes.Confirmed)
                on caseEntity.Id equals confirmedCandidate.WorkId into confirmedRows
            from confirmed in confirmedRows.DefaultIfEmpty()
            join factCandidate in context.CaseDataFields.AsNoTracking()
                    .Where(item => item.FieldName == CaseDataFieldNames.AccidentCircumstances
                        && item.ValueKind == CaseDataCodes.Fact)
                on caseEntity.Id equals factCandidate.WorkId into factRows
            from fact in factRows.DefaultIfEmpty()
            select confirmed != null
                ? confirmed.Value == CaseDataFieldValues.ClearedValue ? null : confirmed.Value
                : fact != null ? fact.Value : draft!.AccidentCircumstances)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<SearchCasesResult> SearchAsync(
        SearchCasesQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = ApplySearchFilters(SearchRows(context, query.Filters.IncludeTriage), query.Filters);

        if (query.Order is CaseSearchOrder.LastUpdateAsc or CaseSearchOrder.LastUpdateDesc)
        {
            return await SearchByLastUpdateAsync(context, rows, query, cancellationToken);
        }

        var skip = checked((query.Page - 1) * query.PageSize);
        var ordered = OrderPage(context, rows, query.Order);
        var page = await ordered
            .ThenBy(item => item.Reference)
            .ThenBy(item => item.CaseId)
            .Skip(skip)
            .Take(query.PageSize + 1)
            .ToArrayAsync(cancellationToken);
        var hasNextPage = page.Length > query.PageSize;
        var now = timeProvider.GetUtcNow();
        var items = page
            .Take(query.PageSize)
            .Select(item => MapSearchItem(item, now))
            .ToArray();

        return new(
            items,
            query.Page,
            query.PageSize,
            query.Page > 1,
            hasNextPage);
    }

    /// <summary>
    /// The matching and order of <see cref="SearchAsync"/> with Triage Cases,
    /// over <see cref="SuggestionRows"/> and selecting only what a suggestion
    /// shows.
    /// </summary>
    public async Task<IReadOnlyList<CaseSuggestion>> SuggestAsync(
        string term,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = ApplySearchFilters(SuggestionRows(context), new CaseSearchFilters(Query: term));
        var page = await OrderPage(context, rows, CaseSearchOrder.ReceivedDesc)
            .ThenBy(item => item.Reference)
            .ThenBy(item => item.CaseId)
            .Take(limit)
            .Select(item => new
            {
                item.CaseId,
                item.Reference,
                item.AuditReference,
                item.CaseType,
                item.State,
                item.HasOpenQuery,
                item.Registration,
                item.Claimant
            })
            .ToArrayAsync(cancellationToken);

        return page.Select(item => new CaseSuggestion(
                item.CaseId,
                item.Reference,
                item.AuditReference,
                CaseTypeCodes.Parse(item.CaseType),
                LifecycleStateOf(item.CaseType, item.State),
                TriageStateOf(item.CaseType, item.State),
                item.HasOpenQuery,
                item.Registration,
                item.Claimant))
            .ToArray();
    }

    private async Task<SearchCasesResult> SearchByLastUpdateAsync(
        PegasusDbContext context, IQueryable<SearchRow> rows, SearchCasesQuery query, CancellationToken cancellationToken)
    {
        // Mirrors CaseLastUpdateDate.Select; keep the SQL-translatable expression
        // here and compare both owners across every branch in integration tests.
        var candidates = from row in rows
                         join candidate in LastUpdateRows(context) on row.CaseId equals candidate.CaseId into updates
                         from update in updates.DefaultIfEmpty()
                         select new
                         {
                             Row = row,
                             EventType = update!.EventType,
                             Reason = update.Reason,
                             EventAt = update.OccurredAtUtc,
                             Date = update!.OccurredAtUtc != null
                                 && (row.StateEnteredAtUtc == null || update.OccurredAtUtc >= row.StateEnteredAtUtc)
                                 && (update.EventType != "operator_note" || update.Reason != null)
                                     ? update.OccurredAtUtc!.Value
                                     : row.StateEnteredAtUtc ?? row.CreatedAtUtc
                         };
        var ordered = query.Order == CaseSearchOrder.LastUpdateAsc
            ? candidates.OrderBy(item => item.Date)
            : candidates.OrderByDescending(item => item.Date);
        var page = await ordered.ThenBy(item => item.Row.Reference).ThenBy(item => item.Row.CaseId)
            .Skip(checked((query.Page - 1) * query.PageSize)).Take(query.PageSize + 1)
            .ToArrayAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var items = page.Take(query.PageSize).Select(item => MapSearchItem(item.Row, now) with
        {
            LastUpdateAtUtc = item.Date,
            LastUpdateEvent = item.EventType == null ? null : new CaseLastUpdate(
                item.EventType, item.Reason, item.EventAt!.Value)
        }).ToArray();
        return new(items, query.Page, query.PageSize, query.Page > 1, page.Length > query.PageSize);
    }

    /// <summary>
    /// The keyset-paged sibling of <see cref="SearchAsync"/>:
    /// shares <see cref="SearchRows"/> with it so the two entry points can
    /// never read a different projection. The after-values are the decoded
    /// cursor's position, both null on the first page; text columns
    /// keyset-compare with <c>string.CompareTo</c>, which the EF Core SQL Server
    /// provider translates to the column's own comparison, as the ORDER BY
    /// sorts; it does not translate the overloads taking a
    /// <see cref="StringComparison"/>.
    /// A Case without a registration or claimant (null or empty) comes last
    /// in either direction, so a null <paramref name="afterSortText"/> with an
    /// identifier means the cursor stands among those Cases.
    /// </summary>
    public async Task<IReadOnlyList<CaseSearchItem>> SearchByCursorAsync(
        CaseSearchFilters filters,
        CaseSearchOrder order,
        DateTimeOffset? afterReceivedAtUtc,
        string? afterSortText,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filters);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = ApplySearchFilters(SearchRows(context, filters.IncludeTriage), filters);
        if (afterId is { } id)
        {
            rows = ApplyCursorPredicate(rows, order, afterReceivedAtUtc, afterSortText, id);
        }

        // The tie-break must run the same direction as the primary column so
        // it agrees with ApplyCursorPredicate's "< (k, id)" / "> (k, id)"
        // keyset test below — unlike the numbered SearchAsync, which always
        // ties on ascending Reference/CaseId because it pages by
        // Skip/Take and never re-derives a predicate from the last row.
        var ordered = OrderKeyset(rows, order);
        var tieBroken = IsDescendingOrder(order)
            ? ordered.ThenByDescending(item => item.CaseId)
            : ordered.ThenBy(item => item.CaseId);
        var page = await tieBroken
            .Take(fetchCount)
            .ToArrayAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        return page.Select(item => MapSearchItem(item, now)).ToArray();
    }

    private static bool IsDescendingOrder(CaseSearchOrder order) => order switch
    {
        CaseSearchOrder.ReceivedAsc
            or CaseSearchOrder.ReferenceAsc
            or CaseSearchOrder.RegistrationAsc
            or CaseSearchOrder.ClaimantAsc
            or CaseSearchOrder.PrincipalAsc => false,
        _ => true
    };

    private static IQueryable<SearchRow> ApplyCursorPredicate(
        IQueryable<SearchRow> rows,
        CaseSearchOrder order,
        DateTimeOffset? afterReceivedAtUtc,
        string? afterSortText,
        Guid afterId) => order switch
    {
        CaseSearchOrder.ReceivedAsc => rows.Where(item =>
            item.ReceivedAtUtc > afterReceivedAtUtc
            || (item.ReceivedAtUtc == afterReceivedAtUtc && item.CaseId > afterId)),
        CaseSearchOrder.ReferenceAsc => rows.Where(item =>
            item.Reference.CompareTo(afterSortText) > 0
            || (item.Reference == afterSortText && item.CaseId > afterId)),
        CaseSearchOrder.ReferenceDesc => rows.Where(item =>
            item.Reference.CompareTo(afterSortText) < 0
            || (item.Reference == afterSortText && item.CaseId < afterId)),
        // A Case without the value comes last either way: after a Case that
        // has one, every such Case follows; after one that has none, only the
        // ones after it by Case id in the direction of the order.
        CaseSearchOrder.RegistrationAsc => afterSortText is null
            ? rows.Where(item => (item.Registration == null || item.Registration == "") && item.CaseId > afterId)
            : rows.Where(item => item.Registration == null || item.Registration == ""
                || item.Registration.CompareTo(afterSortText) > 0
                || (item.Registration == afterSortText && item.CaseId > afterId)),
        CaseSearchOrder.RegistrationDesc => afterSortText is null
            ? rows.Where(item => (item.Registration == null || item.Registration == "") && item.CaseId < afterId)
            : rows.Where(item => item.Registration == null || item.Registration == ""
                || item.Registration.CompareTo(afterSortText) < 0
                || (item.Registration == afterSortText && item.CaseId < afterId)),
        CaseSearchOrder.ClaimantAsc => afterSortText is null
            ? rows.Where(item => (item.Claimant == null || item.Claimant == "") && item.CaseId > afterId)
            : rows.Where(item => item.Claimant == null || item.Claimant == ""
                || item.Claimant.CompareTo(afterSortText) > 0
                || (item.Claimant == afterSortText && item.CaseId > afterId)),
        CaseSearchOrder.ClaimantDesc => afterSortText is null
            ? rows.Where(item => (item.Claimant == null || item.Claimant == "") && item.CaseId < afterId)
            : rows.Where(item => item.Claimant == null || item.Claimant == ""
                || item.Claimant.CompareTo(afterSortText) < 0
                || (item.Claimant == afterSortText && item.CaseId < afterId)),
        CaseSearchOrder.PrincipalAsc => rows.Where(item =>
            item.Principal.CompareTo(afterSortText) > 0
            || (item.Principal == afterSortText && item.CaseId > afterId)),
        CaseSearchOrder.PrincipalDesc => rows.Where(item =>
            item.Principal.CompareTo(afterSortText) < 0
            || (item.Principal == afterSortText && item.CaseId < afterId)),
        _ => rows.Where(item =>
            item.ReceivedAtUtc < afterReceivedAtUtc
            || (item.ReceivedAtUtc == afterReceivedAtUtc && item.CaseId < afterId))
    };

    /// <summary>
    /// The <see cref="SearchAsync"/> filter translation, shared with
    /// <see cref="SearchByCursorAsync"/> so the numbered and
    /// cursor search entry points can never read a different set of rows for
    /// the same filters.
    /// </summary>
    private static IQueryable<SearchRow> ApplySearchFilters(IQueryable<SearchRow> rows, CaseSearchFilters filters)
    {
        if (filters.Query is { } globalQuery)
        {
            var compactRegistrationQuery = string.Concat(
                globalQuery.Where(char.IsLetterOrDigit)).ToUpperInvariant();
            var hasRegistrationQuery = compactRegistrationQuery.Length > 0;
            var principalQuery = globalQuery.ToUpperInvariant();
            var hasEngineerQuery = Guid.TryParse(globalQuery, out var engineerQuery);
            rows = rows.Where(item =>
                item.Reference.Contains(globalQuery)
                || item.AuditReference != null && item.AuditReference.Contains(globalQuery)
                || item.Registration != null
                    && hasRegistrationQuery
                    && item.Registration.Replace(" ", "").Replace("-", "")
                        .Contains(compactRegistrationQuery)
                || item.Claimant != null && item.Claimant.Contains(globalQuery)
                || item.ClaimNumber != null && item.ClaimNumber.Contains(globalQuery)
                || item.Principal == principalQuery
                || hasEngineerQuery && item.EngineerId == engineerQuery);
        }

        if (filters.CaseReference is { } caseReference)
        {
            rows = rows.Where(item =>
                item.Reference.Contains(caseReference)
                || item.AuditReference != null && item.AuditReference.Contains(caseReference));
        }
        if (filters.Registration is { } registration)
        {
            rows = rows.Where(item => item.Registration != null
                && item.Registration.Replace(" ", "").Replace("-", "") == registration);
        }
        if (filters.Claimant is { } claimant)
        {
            rows = rows.Where(item => item.Claimant != null && item.Claimant.Contains(claimant));
        }
        if (filters.ClaimNumber is { } claimNumber)
        {
            rows = rows.Where(item => item.ClaimNumber != null && item.ClaimNumber.Contains(claimNumber));
        }
        if (filters.Principal is { } principal)
        {
            rows = rows.Where(item => item.Principal == principal);
        }
        if (filters.States is { Count: > 0 } states)
        {
            var stateNames = states.Select(state => state.ToString()).ToArray();
            rows = rows.Where(item => stateNames.Contains(item.State));
        }
        if (filters.HasOpenQuery is { } hasOpenQuery)
        {
            rows = rows.Where(item => item.HasOpenQuery == hasOpenQuery);
        }
        if (filters.UrgentOnly)
        {
            rows = rows.Where(item => item.IsUrgent);
        }
        if (filters.EngineerId is { } engineerId)
        {
            rows = filters.Unassigned
                ? rows.Where(item => item.EngineerId == engineerId || item.EngineerId == null)
                : rows.Where(item => item.EngineerId == engineerId);
        }
        else if (filters.Unassigned)
        {
            rows = rows.Where(item => item.EngineerId == null);
        }
        if (filters.ReceivedDate is { } receivedDate)
        {
            var receivedStart = LondonCalendar.StartOfDay(receivedDate);
            var receivedEnd = LondonCalendar.StartOfNextDay(receivedDate);
            rows = rows.Where(item => item.ReceivedAtUtc >= receivedStart
                && (receivedEnd == null || item.ReceivedAtUtc < receivedEnd));
        }
        if (filters.FromDate is { } fromDate)
        {
            var from = LondonCalendar.StartOfDay(fromDate);
            rows = rows.Where(item => item.ReceivedAtUtc >= from);
        }
        if (filters.ToDate is { } toDate && LondonCalendar.StartOfNextDay(toDate) is { } to)
        {
            rows = rows.Where(item => item.ReceivedAtUtc < to);
        }
        if (filters.Origin is { } origin)
        {
            rows = rows.Where(item => item.Origin == origin);
        }

        return rows;
    }

    private static IOrderedQueryable<SearchRow> OrderRows(IQueryable<SearchRow> rows, CaseSearchOrder order) =>
        order switch
        {
            CaseSearchOrder.ReceivedAsc => rows.OrderBy(item => item.ReceivedAtUtc),
            CaseSearchOrder.ReferenceAsc => rows.OrderBy(item => item.Reference),
            CaseSearchOrder.ReferenceDesc => rows.OrderByDescending(item => item.Reference),
            CaseSearchOrder.RegistrationAsc => rows.OrderBy(item => item.Registration),
            CaseSearchOrder.RegistrationDesc => rows.OrderByDescending(item => item.Registration),
            CaseSearchOrder.ClaimantAsc => rows.OrderBy(item => item.Claimant),
            CaseSearchOrder.ClaimantDesc => rows.OrderByDescending(item => item.Claimant),
            CaseSearchOrder.PrincipalAsc => rows.OrderBy(item => item.Principal),
            CaseSearchOrder.PrincipalDesc => rows.OrderByDescending(item => item.Principal),
            _ => rows.OrderByDescending(item => item.ReceivedAtUtc)
        };

    /// <summary>
    /// The keyset search's order: <see cref="OrderRows"/>, except that a Case
    /// without a registration or claimant comes last in either direction, as
    /// <see cref="OrderPage"/> has it, which the continuation test above
    /// assumes.
    /// </summary>
    private static IOrderedQueryable<SearchRow> OrderKeyset(IQueryable<SearchRow> rows, CaseSearchOrder order) =>
        order switch
        {
            CaseSearchOrder.RegistrationAsc => rows
                .OrderBy(item => item.Registration == null || item.Registration == "")
                .ThenBy(item => item.Registration ?? ""),
            CaseSearchOrder.RegistrationDesc => rows
                .OrderBy(item => item.Registration == null || item.Registration == "")
                .ThenByDescending(item => item.Registration ?? ""),
            CaseSearchOrder.ClaimantAsc => rows
                .OrderBy(item => item.Claimant == null || item.Claimant == "")
                .ThenBy(item => item.Claimant ?? ""),
            CaseSearchOrder.ClaimantDesc => rows
                .OrderBy(item => item.Claimant == null || item.Claimant == "")
                .ThenByDescending(item => item.Claimant ?? ""),
            _ => OrderRows(rows, order)
        };

    /// <summary>
    /// The numbered search's order. A row without the sorted value comes last
    /// in either direction.
    /// </summary>
    private static IOrderedQueryable<SearchRow> OrderPage(
        PegasusDbContext context,
        IQueryable<SearchRow> rows,
        CaseSearchOrder order)
    {
        var users = context.Users;
        var held = nameof(CaseLifecycleState.Held);
        return order switch
        {
            CaseSearchOrder.RegistrationAsc => rows
                .OrderBy(item => item.Registration == null || item.Registration == "")
                .ThenBy(item => item.Registration),
            CaseSearchOrder.RegistrationDesc => rows
                .OrderBy(item => item.Registration == null || item.Registration == "")
                .ThenByDescending(item => item.Registration),
            CaseSearchOrder.ClaimantAsc => rows
                .OrderBy(item => item.Claimant == null || item.Claimant == "")
                .ThenBy(item => item.Claimant),
            CaseSearchOrder.ClaimantDesc => rows
                .OrderBy(item => item.Claimant == null || item.Claimant == "")
                .ThenByDescending(item => item.Claimant),
            CaseSearchOrder.DueAsc => rows
                .OrderBy(item => item.NextChaseAtUtc == null && item.DueBy == null)
                .ThenBy(DueInstant),
            CaseSearchOrder.DueDesc => rows
                .OrderBy(item => item.NextChaseAtUtc == null && item.DueBy == null)
                .ThenByDescending(DueInstant),
            // By the words the row shows: an id with no account reads Former staff.
            CaseSearchOrder.EngineerAsc => rows
                .OrderBy(item => item.EngineerId == null)
                .ThenBy(item => users.Where(user => user.Id == item.EngineerId).Select(user => user.UserName).FirstOrDefault()
                    ?? ActorDisplayNames.FormerStaff),
            CaseSearchOrder.EngineerDesc => rows
                .OrderBy(item => item.EngineerId == null)
                .ThenByDescending(item => users.Where(user => user.Id == item.EngineerId).Select(user => user.UserName).FirstOrDefault()
                    ?? ActorDisplayNames.FormerStaff),
            CaseSearchOrder.StageAsc => rows
                .OrderBy(item => item.State == held && item.HoldReviewOn != null ? 0 : 1)
                .ThenBy(item => item.HoldReviewOn),
            CaseSearchOrder.StageDesc => rows
                .OrderByDescending(item => item.State == held && item.HoldReviewOn != null ? 0 : 1)
                .ThenByDescending(item => item.HoldReviewOn),
            CaseSearchOrder.HoldReviewAsc => rows
                .OrderBy(item => item.HoldReviewOn == null)
                .ThenBy(item => item.HoldReviewOn),
            CaseSearchOrder.HoldReviewDesc => rows
                .OrderBy(item => item.HoldReviewOn == null)
                .ThenByDescending(item => item.HoldReviewOn),
            // CaseSearchItem.CreatedAtUtc in SQL.
            CaseSearchOrder.CreatedAsc => rows
                .OrderBy(item => item.CreatedAtUtc),
            CaseSearchOrder.CreatedDesc => rows
                .OrderByDescending(item => item.CreatedAtUtc),
            _ => OrderRows(rows, order)
        };
    }

    /// <summary>
    /// <see cref="CaseDuePolicy.DueAt"/> as SQL Server orders it: the next chase
    /// instant, else the midnight London ends the Due by day at.
    /// </summary>
    private static readonly Expression<Func<SearchRow, DateTimeOffset?>> DueInstant = item =>
        item.NextChaseAtUtc ?? (DateTimeOffset?)EF.Functions.AtTimeZone(
            EF.Functions.DateTimeFromParts(
                item.DueBy!.Value.AddDays(1).Year,
                item.DueBy!.Value.AddDays(1).Month,
                item.DueBy!.Value.AddDays(1).Day,
                0,
                0,
                0,
                0),
            "GMT Standard Time");

    /// <summary>
    /// The case's summary, workflow and active-lease facts, with the
    /// document, history and open-task lists reduced to a single count query
    /// each instead of materializing every row.
    /// </summary>
    public async Task<CaseHeader?> GetHeaderAsync(
        GetCaseHeaderQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .Include(item => item.Case)
                .ThenInclude(item => item.Principal)
            .Include(item => item.ReportApproval)
            .Include(item => item.ReportSentEvidence)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == query.CaseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        var summaryRow = await SearchRows(context)
            .SingleAsync(item => item.CaseId == query.CaseId, cancellationToken);
        // The three counts are one command: a header read is a handful of round
        // trips, and each one is paid for by every page that shows a Case.
        var openTaskState = nameof(CaseTaskState.Open);
        var timeline = TimelineRows(context, query.CaseId);
        var counts = await context.Cases
            .AsNoTracking()
            .Where(item => item.Id == query.CaseId)
            .Select(item => new
            {
                Documents = context.Set<CaseDocumentEntity>().Count(document =>
                    document.CaseId == query.CaseId && document.CustodySubfolder == null),
                History = timeline.Count(),
                OpenTasks = context.Set<CaseTaskEntity>()
                    .Count(task => task.CaseId == query.CaseId && task.State == openTaskState)
            })
            .SingleAsync(cancellationToken);

        return new CaseHeader(
            MapSearchItem(summaryRow, timeProvider.GetUtcNow()),
            MapWorkflow(workflow),
            ResolveActiveLease(workflow, timeProvider.GetUtcNow()),
            counts.Documents,
            counts.History,
            counts.OpenTasks,
            await CaseWorkScope.LoadSetAsync(context, query.CaseId, cancellationToken));
    }

    public async Task<CaseSectionFrame?> GetSectionFrameAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .Include(item => item.Case)
                .ThenInclude(item => item.Principal)
            .Include(item => item.ReportApproval)
            .Include(item => item.ReportSentEvidence)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        var openSchedules = EfScheduledMailStore.OpenRows(context);
        var summaryRow = await SearchRows(context).Where(item => item.CaseId == caseId)
            .Select(item => new { Summary = item, ScheduledEmailCount = openSchedules
                .Count(row => row.CaseId == item.CaseId) }).SingleAsync(cancellationToken);
        var summary = MapSearchItem(summaryRow.Summary, timeProvider.GetUtcNow());
        var frame = await WithAuditFactsAsync(
            context,
            CreateSectionFrame(
                summary, workflow, await CaseWorkScope.LoadSetAsync(context, caseId, cancellationToken)),
            workflow.Case.Principal,
            cancellationToken);
        return frame with { ScheduledEmailCount = summaryRow.ScheduledEmailCount };
    }

    /// <summary>
    /// The Claim Source's Audit reports rule (Inspection + Audit Cases with no
    /// Audit yet) and the primary outcome cells an unpaired PCH standalone
    /// Audit Case needs for <see cref="AuditPolicy.TakesAuditStep(CaseSectionFrame)"/>;
    /// on a Case with its Audit, whether that Audit's report was sent or may be.
    /// </summary>
    private static async Task<CaseSectionFrame> WithAuditFactsAsync(
        PegasusDbContext context, CaseSectionFrame frame, PrincipalEntity principal, CancellationToken cancellationToken)
    {
        if (frame.Works is not { } works)
        {
            return frame;
        }

        if (works.Audit is { } audit)
        {
            return frame with
            {
                AuditSentOrSending = frame.Workflow.ReportSentEvidence is not null
                    || audit.DeclaredReportSent is not null
                    || await EfCaseReportSendHistoryQueries.SentOrSendingAsync(context, audit.Id, cancellationToken)
            };
        }

        if (frame.Summary.CaseType == CaseType.InspectionAndAudit)
        {
            frame = frame with
            {
                AuditLimit = await EfCaseAuditLimit.ReadAsync(context, works.Primary.Id, cancellationToken)
            };
        }

        var auditAllowed = AuditPolicy.Refusal(frame.Summary.CaseType, frame.Workflow, frame.Works, frame.AuditLimit) is null;
        var needsAuditStep = auditAllowed && frame.Summary.CaseType == CaseType.Audit
            && frame.Workflow.AuditWorkflow == AuditWorkflowKind.OriginalEngineerReport
            && string.Equals(frame.Summary.Principal, "PCH", StringComparison.OrdinalIgnoreCase);
        var canOfferEarly = auditAllowed && principal.CourtPartsOmissions != 0;
        if (!needsAuditStep && !canOfferEarly)
            return frame with { PrimaryCourtPartsOmissions = CourtPartsOmissions.FromStorage(principal.CourtPartsOmissions) };

        var outcomes = await context.CaseAssessmentFields.AsNoTracking()
                .Where(field => field.WorkId == works.Primary.Id
                    && (field.FieldPath == AssessmentVocabulary.OriginalReportOutcome
                        || field.FieldPath == AssessmentVocabulary.Outcome))
                .Select(field => new { field.FieldPath, field.Value })
                .ToListAsync(cancellationToken);
        var outcome = outcomes.SingleOrDefault(item => item.FieldPath == AssessmentVocabulary.Outcome)?.Value;
        var changesReport = false;
        if (outcome is "total_loss" or "repairable" or "cash_in_lieu" or "contract_repair")
        {
            var parts = CourtPartsOmissions.FromStorage(principal.CourtPartsOmissions)
                .For(AssessmentReportOutcomes.Parse(outcome));
            var addressee = EfOrganizationAdministration.ReadReportAddressee(principal)
                .ForCase(principal.ReferenceScheme == PrincipalReferenceSchemes.Registration);
            var courtLine = addressee.Mode == PrincipalReportAddresseeMode.TypedLines
                ? (addressee.TypedLines ?? string.Empty).Split('\n').Any(CourtPartsPolicy.IsCourtLine)
                : addressee.ReportFaoTheCourt || addressee.FeeNoteFaoTheCourt;
            changesReport = CourtPartsPolicy.ChangesReport(parts, courtLine);
        }
        frame = frame with
        {
            PrimaryOriginalReportOutcome = needsAuditStep
                ? outcomes.SingleOrDefault(item => item.FieldPath == AssessmentVocabulary.OriginalReportOutcome)?.Value
                : null,
            PrimaryAssessmentOutcome = needsAuditStep ? outcome : null,
            PrimaryCourtPartsChange = changesReport,
            PrimaryCourtPartsOmissions = CourtPartsOmissions.FromStorage(principal.CourtPartsOmissions)
        };

        return frame;
    }

    /// <summary>
    /// The first-response frame excludes every lazily mounted body. Documents
    /// remain because the always-rendered Report section consumes them.
    /// </summary>
    public async Task<CasePageFrameData?> GetPageFrameAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .Include(item => item.Case)
                .ThenInclude(item => item.Principal)
            .Include(item => item.ReportApproval)
            .Include(item => item.ReportSentEvidence)
            .Include(item => item.DueWork)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        // The workflow decides whether the Case exists; once it does, the other
        // reads are independent. Three chains run side by side, each on its own
        // context: the frame (on this one), the documents, and the notes with
        // the linked Triage.
        var framing = ReadFrameAsync(context, workflow, caseId, cancellationToken);
        var documents = ((ICaseDocumentQueries)this).ListAsync(caseId, cancellationToken);
        var related = ReadNotesAndTriageAsync(workflow, caseId, cancellationToken);
        await Task.WhenAll(framing, documents, related);
        var (frame, linkedCancellationMessageId) = framing.Result;
        // The three chains have ended, so this context is free again.
        var (alerts, pinnedNotes) = await EfCaseAlertStore.ReadForPageAsync(context, workflow, cancellationToken);
        return new(
            frame,
            documents.Result,
            related.Result.RecordNotes,
            linkedCancellationMessageId,
            related.Result.LinkedTriage,
            // Once Report sent is recorded the Next action lists the open tasks and
            // they grey Mark completed and Archive (operator, 6 October 2026). A
            // closed, unarchived Case offers Archive whether or not a report was
            // sent, so it reads them too; any other unsent Case reads none.
            frame.Workflow.ReportSentEvidence is not null
                || frame.Works?.Current.DeclaredReportSent is not null
                || (frame.Workflow.Archive is null && CaseLifecycleRules.IsTerminal(frame.Workflow.State))
                ? await EfCaseTaskStore.ReadOpenAsync(context, caseId, cancellationToken)
                : [])
        {
            // The Next action's Resolve query route: read only while the
            // workflow says a query is open.
            OldestOpenQuery = workflow.HasOpenQuery
                ? await ReadOldestOpenQueryAsync(context, caseId, cancellationToken)
                : null,
            Alerts = alerts,
            PinnedNotes = pinnedNotes,
            // The open task that stands in for the Next action, where the Case has one to replace.
            TakeoverTask = CaseTaskSchedule.CanReplaceNextAction(frame.Workflow)
                ? await EfCaseTaskStore.ReadTakeoverAsync(context, caseId, cancellationToken)
                : null
        };
    }

    private async Task<(CaseSectionFrame Frame, Guid? LinkedCancellationMessageId)> ReadFrameAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var openSchedules = EfScheduledMailStore.OpenRows(context);
        var summaryRow = await SearchRows(context).Where(item => item.CaseId == caseId)
            .Select(item => new { Summary = item, ScheduledEmailCount = openSchedules
                .Count(row => row.CaseId == item.CaseId) }).SingleAsync(cancellationToken);
        var summary = MapSearchItem(summaryRow.Summary, timeProvider.GetUtcNow());
        var frame = await WithAuditFactsAsync(
            context,
            CreateSectionFrame(
                summary, workflow, await CaseWorkScope.LoadSetAsync(context, caseId, cancellationToken)),
            workflow.Case.Principal,
            cancellationToken);
        frame = frame with { ScheduledEmailCount = summaryRow.ScheduledEmailCount };
        // The Next action's cancellation row reads the linked mail's current
        // classification on every render, and only while the Case can show one.
        return (
            frame,
            CaseCancellationNotice.Applies(frame.Workflow)
                ? await ReadLinkedCancellationMessageIdAsync(context, caseId, cancellationToken)
                : null);
    }

    private async Task<(CaseRecordNotes RecordNotes, IReadOnlyList<CaseLinkedTriage> LinkedTriage)>
        ReadNotesAndTriageAsync(CaseWorkflowEntity workflow, Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var recordNotes = await ReadRecordNotesAsync(context, workflow, caseId, cancellationToken);
        return (recordNotes, await ReadLinkedTriageAsync(context, caseId, cancellationToken));
    }

    async Task<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>> IAvailableReportSentEvidenceQueries.ListForWorkAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var currentId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var workId = work == CaseWorkSelector.Primary ? caseId : currentId;
        // The current work's link is on the workflow, a past work's on its own row.
        var ofWorkflow = context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.ReportSentEvidenceId);
        var ofPastWorks = context.ActiveCaseWorks.Where(item => item.CaseId == caseId && item.Id != currentId)
            .Select(item => item.ReportSentEvidenceId);
        var ofThisWork = workId == currentId ? ofWorkflow : ofPastWorks;
        var ofTheOtherWork = workId == currentId ? ofPastWorks : ofWorkflow;
        var rows = await (
                from evidence in context.CaseReportSentEvidence.AsNoTracking()
                join operation in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                    on evidence.ImmutableItemIdentity equals operation.ObservedSentImmutableMessageId
                join mailbox in context.Set<ApprovedMailboxEntity>().AsNoTracking()
                    on operation.MailboxId equals mailbox.Id
                from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                where generation.CaseId == caseId
                    && generation.WorkId == workId
                    && (operation.ContextId == generation.Id || operation.SecondContextId == generation.Id)
                    && operation.Purpose == StaffMailPurpose.CaseReport
                    && operation.State == StaffMailState.Sent
                    && (evidence.CaseId == null
                        // One send of both reports links to each work in turn.
                        || (evidence.CaseId == caseId
                            && ofTheOtherWork.Any(id => id == evidence.Id)
                            && !ofThisWork.Any(id => id == evidence.Id)
                            && context.Set<CaseReportGenerationEntity>().Any(other => other.CaseId == caseId
                                && other.WorkId != workId
                                && (operation.ContextId == other.Id || operation.SecondContextId == other.Id))))
                    && evidence.DiscoveredByKind == nameof(ActorKind.SystemWorker)
                    && evidence.MailboxIdentity == mailbox.Address
                select evidence)
            .Distinct()
            .OrderByDescending(evidence => evidence.SentAtUtc)
            .ThenBy(evidence => evidence.Id)
            .ToArrayAsync(cancellationToken);
        return rows.Select(MapRetainedEvidence).ToArray();
    }

    async Task<IReadOnlyList<RetainedApprovedMailboxReportSentEvidence>> IAvailableReportSentEvidenceQueries.ListMatchingReportAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid generationId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken);
        var rows = await (
                from evidence in context.CaseReportSentEvidence.AsNoTracking()
                join operation in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
                    on evidence.ImmutableItemIdentity equals operation.ObservedSentImmutableMessageId
                join mailbox in context.Set<ApprovedMailboxEntity>().AsNoTracking()
                    on operation.MailboxId equals mailbox.Id
                join generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
                    on generationId equals generation.Id
                where generation.CaseId == caseId
                    && generation.WorkId == workId
                    && (evidence.CaseId == null || evidence.CaseId == caseId)
                    && evidence.DiscoveredByKind == nameof(ActorKind.SystemWorker)
                    && evidence.MailboxIdentity == mailbox.Address
                    && operation.Purpose == StaffMailPurpose.CaseReport
                    && operation.State == StaffMailState.Sent
                    && operation.MailboxId == mailbox.Id
                    && mailbox.AllowOutgoing
                    && (operation.ContextId == generationId || operation.SecondContextId == generationId)
                select evidence)
            .Distinct()
            .OrderBy(evidence => evidence.SentAtUtc)
            .ThenBy(evidence => evidence.Id)
            .ToArrayAsync(cancellationToken);
        return rows.Select(MapRetainedEvidence).ToArray();
    }

    /// <summary>
    /// The Triage Cases linked to this Case, oldest first, each with its
    /// current finding: the one no later finding supersedes.
    /// </summary>
    private static async Task<IReadOnlyList<CaseLinkedTriage>> ReadLinkedTriageAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var rows = await (
            from triage in context.Triage.AsNoTracking()
            where triage.LinkedInstructionCaseId == caseId
            join caseRow in context.Cases.AsNoTracking() on triage.CaseId equals caseRow.Id
            let finding = context.TriageFindings
                .Where(item => item.TriageCaseId == triage.CaseId
                    && !context.TriageFindings.Any(later => later.SupersedesFindingId == item.Id))
                .OrderByDescending(item => item.RecordedAtUtc)
                .FirstOrDefault()
            orderby triage.CreatedAtUtc, triage.CaseId
            select new
            {
                triage.CaseId,
                caseRow.Reference,
                triage.State,
                Roadworthiness = finding == null ? null : finding.Roadworthiness,
                Assessment = finding == null ? null : finding.Assessment
            })
            .ToListAsync(cancellationToken);
        return rows.Select(row => new CaseLinkedTriage(
                row.CaseId,
                row.Reference,
                EfTriageStore.ParseState(row.State),
                row.Roadworthiness is null ? null : EfTriageStore.ParseRoadworthiness(row.Roadworthiness),
                row.Assessment is null ? null : EfTriageStore.ParseAssessment(row.Assessment)))
            .ToArray();
    }

    /// <summary>
    /// The Notes body has its own read so a mounted section does not materialize
    /// documents, correspondence or other Case bodies merely to show history.
    /// Both tabs' totals are one command, then each tab's page is one. Actor
    /// names are deliberately resolved in Core, where the actor policy
    /// already lives.
    /// </summary>
    public async Task<CaseTimeline> ListTimelineAsync(
        Guid caseId,
        int notesPage,
        int historyPage,
        CancellationToken cancellationToken)
    {
        const string note = AddCaseNote.EventType;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Read through the completed merge. The original note keeps its identity,
        // author and time. It never becomes a workflow event or a pinnable Case note.
        var notes = context.CaseWorkflowEvents
            .Where(item => item.CaseId == caseId && item.EventType == note)
            .Select(item => new
            {
                item.Id, item.ActorSubjectId, item.ActorKind, item.ViaConnector, item.OccurredAtUtc,
                item.Reason, item.BeforeVersion, item.AfterVersion,
                ImageIntakeId = (Guid?)null, UnidentifiedItemId = (Guid?)null, Reference = (string?)null
            })
            .Concat(EfIntakeRecordTimelineStore.OnCases(context, context.Cases.Where(row => row.Id == caseId).Select(row => row.Id))
                .Select(source => new
                {
                    source.Note.Id, source.Note.ActorSubjectId, source.Note.ActorKind, source.Note.ViaConnector, source.Note.OccurredAtUtc,
                    Reason = (string?)source.Note.Note, BeforeVersion = 0L, AfterVersion = 0L,
                    source.Note.ImageIntakeId, source.Note.UnidentifiedItemId, Reference = (string?)source.Reference
                }));
        var history = TimelineRows(context, caseId).Where(item => item.EventType != note);
        var totals = await context.Cases
            .AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => new
            {
                Notes = notes.Count(),
                History = history.Count(),
                Pinned = context.CaseNotePins.Where(pin => pin.CaseId == item.Id).Select(pin => pin.NoteId).ToList()
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (totals is null)
        {
            return new(CaseTimelinePage.Empty, CaseTimelinePage.Empty);
        }

        var page = CaseTimelinePage.Clamp(notesPage, totals.Notes);
        CaseHistoryEntry[] entries = totals.Notes == 0 ? [] : await notes
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .Skip((page - 1) * CaseTimelinePage.Size)
            .Take(CaseTimelinePage.Size)
            .Select(item => new CaseHistoryEntry(
                note, item.ActorSubjectId, item.ActorKind, item.OccurredAtUtc,
                item.Reason, item.BeforeVersion, item.AfterVersion)
            {
                EntryId = item.Id,
                ViaConnector = item.ViaConnector,
                ImageIntakeId = item.ImageIntakeId,
                ImageIntakeReference = item.ImageIntakeId != null ? item.Reference : null,
                UnidentifiedItemId = item.UnidentifiedItemId,
                UnidentifiedReference = item.UnidentifiedItemId != null ? item.Reference : null
            })
            .ToArrayAsync(cancellationToken);
        return new(
            new(entries, totals.Notes, page),
            await TimelinePageAsync(history, totals.History, historyPage, cancellationToken))
        {
            PinnedNoteIds = totals.Pinned
        };
    }

    private static async Task<CaseTimelinePage> TimelinePageAsync(
        IQueryable<CaseWorkflowEventEntity> rows,
        int total,
        int requestedPage,
        CancellationToken cancellationToken)
    {
        var page = CaseTimelinePage.Clamp(requestedPage, total);
        if (total == 0)
        {
            return new([], 0, page);
        }

        var entities = await rows
            .AsNoTracking()
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .Skip((page - 1) * CaseTimelinePage.Size)
            .Take(CaseTimelinePage.Size)
            .ToArrayAsync(cancellationToken);
        return new(entities.Select(MapHistoryEntry).ToArray(), total, page);
    }

    /// <summary>
    /// The Case's timeline: every workflow event but a Case save that a later
    /// save of the same session carried on.
    /// The saves of one session record the version the session opened at,
    /// and the latest of them lists every field the session changed, so the
    /// session shows once. No two sessions open at one version, so a save
    /// that carried no session on always shows.
    /// </summary>
    private static IQueryable<CaseWorkflowEventEntity> TimelineRows(PegasusDbContext context, Guid caseId)
    {
        const string saved = EfCaseWorkspaceStore.EventType;
        return context.CaseWorkflowEvents.Where(item => item.CaseId == caseId
            && (item.EventType != saved
                || !context.CaseWorkflowEvents.Any(later => later.CaseId == caseId
                    && later.EventType == saved
                    && later.BeforeVersion == item.BeforeVersion
                    && later.AfterVersion > item.AfterVersion)));
    }

    /// <summary>
    /// A reference-only projection for bounded operational rows.  It avoids
    /// loading the full Case header, workflow or any document/history body.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, string>> GetReferencesAsync(
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caseIds);
        if (caseIds.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var ids = caseIds.Distinct().ToArray();
        var rows = await context.Set<CaseEntity>()
            .AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.Reference })
            .ToArrayAsync(cancellationToken);
        return rows.ToDictionary(item => item.Id, item => item.Reference);
    }

    /// <summary>
    /// The Files body projection.  It shares the document mapping used by the
    /// full Case read, but deliberately omits history, tasks, chaser, custody
    /// preparations and record notes.
    /// </summary>
    public async Task<CaseFilesSectionData?> GetFilesSectionAsync(
        Guid caseId,
        bool includeDocuments,
        CaseSectionFrame? frame,
        CancellationToken cancellationToken)
    {
        if (frame is not null
            && (frame.Summary.CaseId != caseId || frame.Workflow.CaseId != caseId))
        {
            throw new ArgumentException("The Case section frame belongs to another Case.", nameof(frame));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (frame is null)
        {
            var workflow = await context.CaseWorkflows
                .AsNoTracking()
                .Include(item => item.Case)
                    .ThenInclude(item => item.Principal)
                .Include(item => item.ReportApproval)
                .Include(item => item.ReportSentEvidence)
                .Include(item => item.DueWork)
                .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
            if (workflow is null)
            {
                return null;
            }

            var summary = MapSearchItem(await SearchRows(context)
                .SingleAsync(item => item.CaseId == caseId, cancellationToken), timeProvider.GetUtcNow());
            frame = CreateSectionFrame(
                summary, workflow, await CaseWorkScope.LoadSetAsync(context, caseId, cancellationToken));
        }

        ArgumentNullException.ThrowIfNull(frame);
        var sectionFrame = frame;
        IReadOnlyList<CaseDocument> documents = includeDocuments
            ? await ReadDocumentsAsync(context, caseId, cancellationToken)
            : [];
        var correspondenceEmails = await ReadCorrespondenceEmailsAsync(context, caseId, cancellationToken);
        // The Audit facts the Files section needs are not on the section
        // frame a caller may hand in, so read them in one narrow projection.
        var holdKey = EfCaseFolderHold.OperationKey(caseId);
        var auditFacts = await context.Cases
            .AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => new
            {
                item.StandaloneAuditEvidenceId,
                item.AuditCustodyRemoteId,
                HasAuditWork = item.Works.Any(work => work.UndoneAtUtc == null && work.Kind == CaseWorkKinds.Audit),
                CaseFolderHoldActive = context.ExternalWorkItems.Any(work => work.OperationKey == holdKey
                    && work.State != ExternalWorkStatePersistence.Completed),
                AuditFolderFailed = item.ExternalWork.Any(work =>
                    work.Kind == ExternalWorkKinds.CreateAuditReferenceCustody
                    && work.State == ExternalWorkStatePersistence.Failed)
            })
            .SingleAsync(cancellationToken);
        // The Audit's a. folder: confirmed once it has a Box root, failed when
        // its custody work failed, otherwise still being prepared.
        CaseCustodyState? auditCustodyState = !auditFacts.HasAuditWork
            ? null
            : !string.IsNullOrWhiteSpace(auditFacts.AuditCustodyRemoteId)
                ? CaseCustodyState.Confirmed
                : auditFacts.AuditFolderFailed
                    ? CaseCustodyState.Failed
                    : CaseCustodyState.Pending;
        return new(sectionFrame, documents, sectionFrame.CustodyFolderRemoteId,
            sectionFrame.CustodyState, correspondenceEmails,
            auditFacts.StandaloneAuditEvidenceId,
            auditCustodyState,
            auditFacts.HasAuditWork ? auditFacts.AuditCustodyRemoteId : null)
        {
            CaseFolderHoldActive = auditFacts.CaseFolderHoldActive
        };
    }

    public async Task<CaseRenderLeaseValidation?> GetRenderLeaseValidationAsync(
        Guid caseId,
        string presentedToken,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        return workflow is null
            ? null
            : new(
                workflow.CaseId,
                workflow.Version,
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                workflow.EditLeaseHolder,
                workflow.EditLeaseExpiresAtUtc,
                !string.IsNullOrWhiteSpace(workflow.EditLeaseTokenHash),
                CaseMutationGuard.MatchesRetainedHash(workflow.EditLeaseTokenHash, presentedToken));
    }

    /// <summary>
    /// The one rule for whether a case's edit lease is live, shared by
    /// every read that reports the lease so they can never disagree about
    /// who — if anyone — currently holds it.
    /// </summary>
    private static CaseEditLeaseSnapshot? ResolveActiveLease(CaseWorkflowEntity workflow, DateTimeOffset now) =>
        workflow.EditLeaseHolder is { } holder
            && workflow.EditLeaseExpiresAtUtc is { } expiresAtUtc
            && workflow.EditLeaseOperationKey is { Length: > 0 } operationKey
            && CaseEditAuthority.IsHeld(expiresAtUtc, now)
                ? new CaseEditLeaseSnapshot(
                    holder,
                    CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                    expiresAtUtc,
                    operationKey,
                    workflow.EditLeaseGeneration)
                : null;

    internal static CaseCustodyState ParseCustodyState(string value) => value switch
    {
        "pending" => CaseCustodyState.Pending,
        "confirmed" => CaseCustodyState.Confirmed,
        "failed" => CaseCustodyState.Failed,
        _ => throw new InvalidDataException(
            $"Unknown persisted case custody state '{value}'.")
    };

    private CaseSectionFrame CreateSectionFrame(
        CaseSearchItem summary,
        CaseWorkflowEntity workflow,
        CaseWorkSet works) =>
        new(
            summary,
            MapWorkflow(workflow),
            ResolveActiveLease(workflow, timeProvider.GetUtcNow()),
            workflow.Case.CustodyRootRemoteId,
            ParseCustodyState(workflow.Case.CustodyState),
            works,
            workflow.Case.StandaloneAuditEvidenceId)
        {
            EditRequest = ResolveStandingRequest(workflow, timeProvider.GetUtcNow())
        };

    /// <summary>
    /// The request to edit as the page sees it: only one addressed to the live holder stands;
    /// a request the holder has moved on from is nobody's.
    /// </summary>
    private static CaseEditRequestSnapshot? ResolveStandingRequest(CaseWorkflowEntity workflow, DateTimeOffset now)
    {
        var request = CaseMutationGuard.RetainedRequest(workflow);
        return request is not null
            && CaseEditAuthority.RequestStands(
                request,
                CaseMutationGuard.RetainedHolderKind(workflow.EditLeaseHolderKind),
                workflow.EditLeaseHolder,
                workflow.EditLeaseExpiresAtUtc,
                now)
                ? request
                : null;
    }

    private static async Task<CaseRecordNotes> ReadRecordNotesAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        // One command reads the Principal's notes and the claim source named by
        // the work being edited; the claim source's own notes follow only when
        // there is one.
        var currentWorkIds = CaseWorkScope.SelectedIds(context, caseId, CaseWorkSelector.Current);
        var principal = await context.Organizations.AsNoTracking()
            .Where(item => item.Id == workflow.Case.Principal.OrganizationId)
            .Select(item => new
            {
                item.NotesOnEveryCase,
                ClaimSourceId = context.CaseDataFields
                    .Where(field => currentWorkIds.Contains(field.WorkId)
                        && field.FieldName == CaseDataFieldNames.ClaimSourceId
                        && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact))
                    // Staff's confirmed row (an emptied box reads as none) before a fill's fact.
                    .OrderBy(field => field.ValueKind == CaseDataCodes.Confirmed ? 0 : 1)
                    .Select(field => field.Value)
                    .FirstOrDefault()
            })
            .SingleAsync(cancellationToken);
        return new(
            principal.NotesOnEveryCase,
            Guid.TryParse(principal.ClaimSourceId, out var claimSourceOrganizationId)
                ? await context.Organizations.AsNoTracking()
                    .Where(item => item.Id == claimSourceOrganizationId)
                    .Select(item => item.NotesOnEveryCase)
                    .FirstOrDefaultAsync(cancellationToken)
                : null);
    }

    /// <summary>
    /// The Case's correspondence: every
    /// retained email whose receipt is currently linked to the Case, whatever
    /// its classification - the email the Case was created from, polled mail
    /// associated later, and uploaded .eml files - and every Sent item of a
    /// send Pegasus made for the Case, newest first. Only the two channels an
    /// email arrives through are read, since a receipt token is unique only
    /// within its channel. A Triage Case passes the receipt it was opened
    /// from, which stands as its request e-mail without an intake association
    /// of its own.
    /// </summary>
    internal static async Task<IReadOnlyList<CaseCorrespondenceEmail>> ReadCorrespondenceEmailsAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken,
        Guid? originReceiptId = null)
    {
        var received = await ReadReceivedCorrespondenceAsync(context, caseId, originReceiptId, cancellationToken);
        var sent = await ReadSentCorrespondenceAsync(context, caseId, cancellationToken);
        return received.Concat(sent)
            .OrderByDescending(item => item.ReceivedAtUtc)
            .ThenBy(item => item.RetainedMessageId)
            .ToArray();
    }

    /// <summary>
    /// The Sent items the Sent-evidence poll retained for sends whose observed
    /// Sent item they are, where the send named this Case: a general
    /// correspondence or Triage send by its context, a report send by its
    /// generation's Case. </summary>
    private static async Task<IReadOnlyList<CaseCorrespondenceEmail>> ReadSentCorrespondenceAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var sentScope = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Sent);
        var operations = context.Set<StaffMailSendOperationEntity>().AsNoTracking();
        var generations = context.Set<CaseReportGenerationEntity>().AsNoTracking();
        var rows = await context.RetainedMailboxMessages.AsNoTracking()
            .Where(message => message.FolderScope == sentScope
                && operations.Any(operation =>
                    operation.State == StaffMailState.Sent
                    && operation.ObservedSentImmutableMessageId == message.ImmutableMessageId
                    && operation.MailboxId == message.MailboxId
                    && (operation.Purpose == StaffMailPurpose.CaseReport
                        ? generations.Any(generation =>
                            generation.Id == operation.ContextId && generation.CaseId == caseId)
                        : operation.ContextId == caseId)))
            .Select(item => new
            {
                item.Id,
                item.ReceivedAtUtc,
                item.MailboxAddress,
                item.SenderDisplayName,
                item.SenderAddress,
                item.Subject,
                item.SourceSha256
            })
            .ToArrayAsync(cancellationToken);
        return rows
            .Select(item => new CaseCorrespondenceEmail(
                item.Id,
                item.ReceivedAtUtc,
                item.MailboxAddress,
                item.SenderDisplayName,
                item.SenderAddress ?? item.MailboxAddress,
                item.Subject,
                Classification: null,
                item.SourceSha256,
                IsSent: true))
            .ToArray();
    }

    public async Task<IReadOnlyList<CaseQueryItem>> ListCaseQueriesAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var withdrawn = nameof(CaseQueryClosure.Withdrawn);
        var rows = await context.CaseQueries.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.ClosedAs != withdrawn)
            .ToArrayAsync(cancellationToken);
        var messages = await ReadMessagesByReceiptAsync(
            context,
            rows.Where(item => item.IntakeReceiptId is not null).Select(item => item.IntakeReceiptId!.Value).ToArray(),
            cancellationToken);
        var whatsAppMessages = await ReadWhatsAppMessagesByQueryAsync(
            context,
            rows.Where(item => item.Source == nameof(CaseQuerySource.Staff) && item.Channel == nameof(CaseQueryChannel.WhatsApp))
                .Select(item => item.Id)
                .ToArray(),
            cancellationToken);
        return rows.Select(item => new CaseQueryItem(
                item.Id,
                Enum.Parse<CaseQuerySource>(item.Source),
                item.Channel is null ? null : Enum.Parse<CaseQueryChannel>(item.Channel),
                item.Details,
                item.IntakeReceiptId is { } receiptId ? messages.GetValueOrDefault(receiptId) : null,
                item.RaisedAtUtc,
                item.RaisedByKind,
                item.RaisedBySubjectId,
                item.ClosedAs is null ? null : Enum.Parse<CaseQueryClosure>(item.ClosedAs),
                item.ClosedAtUtc,
                item.ClosedByKind,
                item.ClosedBySubjectId,
                Enum.Parse<CaseQueryCategoryType>(item.CategoryType),
                item.Category is null ? null : Enum.Parse<CaseQueryCategory>(item.Category))
            {
                AssigneeStaffId = item.AssigneeStaffId,
                WhatsAppMessage = whatsAppMessages.GetValueOrDefault(item.Id)
            })
            .ToArray();
    }

    private static async Task<Dictionary<Guid, CaseQueryWhatsAppMessage>> ReadWhatsAppMessagesByQueryAsync(
        PegasusDbContext context,
        Guid[] queryIds,
        CancellationToken cancellationToken)
    {
        if (queryIds.Length == 0)
        {
            return new Dictionary<Guid, CaseQueryWhatsAppMessage>();
        }

        var rows = await (
            from link in context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            where link.CaseQueryId != null && queryIds.Contains(link.CaseQueryId.Value)
            join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                on link.MessageId equals message.Id
            join chat in context.Set<WhatsAppChatEntity>().AsNoTracking()
                on message.ChatId equals chat.Id
            select new
            {
                QueryId = link.CaseQueryId!.Value,
                Message = new CaseQueryWhatsAppMessage(
                    message.Id,
                    chat.Id,
                    chat.DisplayName,
                    message.FromMe,
                    message.IsCollisionEngineersSender,
                    message.SenderDisplayName,
                    message.SenderPhoneNormalized,
                    message.TimestampUtc,
                    message.MessageType,
                    message.Body,
                    message.Caption,
                    message.FileName,
                    message.RevokedAtUtc != null)
            })
            .ToArrayAsync(cancellationToken);

        var result = new Dictionary<Guid, CaseQueryWhatsAppMessage>();
        foreach (var row in rows)
        {
            result.TryAdd(row.QueryId, row.Message);
        }

        return result;
    }

    // The oldest open query decides the Next action's route (operator, 11
    // October 2026): a mail query leads to its message's reply.
    private static async Task<CaseOpenQueryRoute?> ReadOldestOpenQueryAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var oldest = await context.CaseQueries.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.ClosedAtUtc == null)
            .OrderBy(item => item.RaisedAtUtc)
            .ThenBy(item => item.Id)
            .Select(item => new { item.Id, item.Source, item.IntakeReceiptId })
            .FirstOrDefaultAsync(cancellationToken);
        if (oldest is null)
        {
            return null;
        }
        Guid? messageId = null;
        if (oldest.IntakeReceiptId is { } receiptId)
        {
            var token = await context.IntakeReceipts.AsNoTracking()
                .Where(item => item.Id == receiptId)
                .Select(item => item.ExternalReceiptToken)
                .SingleAsync(cancellationToken);
            messageId = await context.RetainedMailboxMessages.AsNoTracking()
                .Where(item => item.ExternalReceiptToken == token)
                .OrderBy(item => item.ReceivedAtUtc)
                .Select(item => (Guid?)item.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }
        return new(oldest.Id, Enum.Parse<CaseQuerySource>(oldest.Source), messageId);
    }

    // The retained message of each tagged receipt, as the Correspondence tab
    // draws it, keyed by the receipt the query names.
    private static async Task<IReadOnlyDictionary<Guid, CaseCorrespondenceEmail>> ReadMessagesByReceiptAsync(
        PegasusDbContext context,
        Guid[] receiptIds,
        CancellationToken cancellationToken)
    {
        if (receiptIds.Length == 0)
        {
            return new Dictionary<Guid, CaseCorrespondenceEmail>();
        }
        var receipts = await context.IntakeReceipts.AsNoTracking()
            .Where(item => receiptIds.Contains(item.Id))
            .Select(item => new
            {
                item.Id,
                item.ExternalReceiptToken,
                Classification = item.MailClassificationDecision,
                EffectiveSenderAddress = item.MailRouteDecision == null ? null : item.MailRouteDecision.EffectiveSenderAddress,
                BodyHead = item.SearchDocuments
                    .Where(document => document.AttachmentFileName == null && document.Text != null)
                    .Select(document => document.Text!.Substring(0, EfRetainedMailboxMessageStore.BodyHeadLength))
                    .FirstOrDefault()
            })
            .ToArrayAsync(cancellationToken);
        var tokens = receipts.Select(item => item.ExternalReceiptToken).Distinct(StringComparer.Ordinal).ToArray();
        var messages = await context.RetainedMailboxMessages.AsNoTracking()
            .Where(item => tokens.Contains(item.ExternalReceiptToken))
            .Select(item => new
            {
                item.Id,
                item.ExternalReceiptToken,
                item.ReceivedAtUtc,
                item.SenderDisplayName,
                item.SenderAddress,
                item.Subject,
                item.BodyExcerpt,
                item.SourceSha256
            })
            .ToArrayAsync(cancellationToken);
        var result = new Dictionary<Guid, CaseCorrespondenceEmail>();
        foreach (var receipt in receipts)
        {
            var message = messages
                .Where(item => item.ExternalReceiptToken == receipt.ExternalReceiptToken)
                .OrderBy(item => item.ReceivedAtUtc)
                .FirstOrDefault();
            if (message is null)
            {
                continue;
            }
            var isStaffForward = receipt.EffectiveSenderAddress is { } effectiveSender
                && !string.Equals(effectiveSender, message.SenderAddress, StringComparison.OrdinalIgnoreCase);
            result[receipt.Id] = new CaseCorrespondenceEmail(message.Id, message.ReceivedAtUtc, receipt.EffectiveSenderAddress,
                message.SenderDisplayName, message.SenderAddress, message.Subject,
                receipt.Classification is null ? null
                    : EfIntakeReceiptStore.MapMailClassificationDecision(receipt.Classification).Category,
                message.SourceSha256)
            {
                ClassificationVersion = receipt.Classification?.Version,
                BodyExcerpt = EfRetainedMailboxMessageStore.CleanedExcerpt(receipt.BodyHead, message.BodyExcerpt, isStaffForward)
            };
        }
        return result;
    }

    private static async Task<IReadOnlyList<CaseCorrespondenceEmail>> ReadReceivedCorrespondenceAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid? originReceiptId,
        CancellationToken cancellationToken)
    {
        var originReceiptIds = originReceiptId is { } origin ? new[] { origin } : [];
        var associatedReceiptIds = context.IntakeManualAssociations.AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => item.IntakeReceiptId)
            .Union(context.CaseIntakeLinks.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => item.IntakeReceiptId));
        var associatedReceipts = await context.IntakeReceipts.AsNoTracking()
            .Where(item => (associatedReceiptIds.Contains(item.Id) || originReceiptIds.Contains(item.Id))
                && (item.SourceChannel == EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox)
                    || item.SourceChannel == EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload)))
            .Select(item => new
            {
                item.Id,
                item.ExternalReceiptToken,
                Classification = item.MailClassificationDecision,
                EffectiveSenderAddress = item.MailRouteDecision == null ? null : item.MailRouteDecision.EffectiveSenderAddress
            })
            .ToArrayAsync(cancellationToken);
        var associations = await CurrentIntakeAssociations.ReadAsync(
            context, associatedReceipts.Select(item => item.Id).ToArray(), cancellationToken);
        var linkedReceipts = associatedReceipts
            .Where(item => originReceiptIds.Contains(item.Id)
                || (associations.Current.TryGetValue(item.Id, out var association) && association.CaseId == caseId))
            .ToArray();
        var tokens = linkedReceipts.Select(item => item.ExternalReceiptToken).Distinct(StringComparer.Ordinal).ToArray();
        var messages = tokens.Length == 0
            ? []
            : await context.RetainedMailboxMessages.AsNoTracking()
                .Where(item => tokens.Contains(item.ExternalReceiptToken))
                .Select(item => new
                {
                    item.Id,
                    item.ExternalReceiptToken,
                    item.ReceivedAtUtc,
                    item.SenderDisplayName,
                    item.SenderAddress,
                    item.Subject,
                    item.SourceSha256
                })
                .ToArrayAsync(cancellationToken);
        var receiptByToken = linkedReceipts.ToDictionary(item => item.ExternalReceiptToken, StringComparer.Ordinal);
        var withdrawn = nameof(CaseQueryClosure.Withdrawn);
        var queryRows = await context.CaseQueries.AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.IntakeReceiptId != null
                && item.ClosedAs != withdrawn)
            .Select(item => new { item.Id, item.IntakeReceiptId, item.ClosedAtUtc, item.AssigneeStaffId, item.CategoryType, item.Category })
            .ToArrayAsync(cancellationToken);
        var assigneeIds = queryRows
            .Where(item => item.AssigneeStaffId is not null)
            .Select(item => item.AssigneeStaffId!.Value)
            .Distinct()
            .ToArray();
        var assigneeNames = assigneeIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await context.Users.AsNoTracking()
                .Where(user => assigneeIds.Contains(user.Id) && user.UserName != null)
                .ToDictionaryAsync(user => user.Id, user => user.UserName!, cancellationToken);
        // One non-withdrawn query per message is the rule; should a second ever
        // stand, the open one (else the latest) is shown rather than the page failing.
        var queryByReceipt = queryRows
            .GroupBy(item => item.IntakeReceiptId!.Value)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var item = group.OrderBy(row => row.ClosedAtUtc is null ? 0 : 1).ThenByDescending(row => row.ClosedAtUtc).First();
                    return new CaseQuerySummary(
                        item.Id,
                        item.ClosedAtUtc is null,
                        item.AssigneeStaffId is { } assignee && assigneeNames.TryGetValue(assignee, out var name) ? name : null,
                        Enum.Parse<CaseQueryCategoryType>(item.CategoryType),
                        item.Category is null ? null : Enum.Parse<CaseQueryCategory>(item.Category));
                });
        return messages.Select(item =>
            {
                var receipt = receiptByToken[item.ExternalReceiptToken];
                return new CaseCorrespondenceEmail(item.Id, item.ReceivedAtUtc, receipt.EffectiveSenderAddress,
                    item.SenderDisplayName, item.SenderAddress, item.Subject,
                    receipt.Classification is null ? null
                        : EfIntakeReceiptStore.MapMailClassificationDecision(receipt.Classification).Category,
                    item.SourceSha256)
                {
                    ClassificationVersion = receipt.Classification?.Version,
                    Query = queryByReceipt.GetValueOrDefault(receipt.Id)
                };
            })
            .OrderByDescending(item => item.ReceivedAtUtc)
            .ThenBy(item => item.RetainedMessageId)
            .ToArray();
    }

    /// <summary>
    /// The newest retained email currently linked to the Case whose current
    /// category is Cancellation, in one command. It keeps the rules the
    /// correspondence read applies in memory: an email channel; an active
    /// manual association to this Case, or no manual association and an
    /// accepted link to it (<see cref="CurrentIntakeAssociations"/>); and the
    /// persisted category, which ignores the decision's outcome.
    /// </summary>
    private static Task<Guid?> ReadLinkedCancellationMessageIdAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        var manualUpload = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload);
        var cancellation = MailCategories.Code(MailCategory.Cancellation);
        return context.IntakeReceipts.AsNoTracking()
            .Where(item => (item.SourceChannel == mailbox || item.SourceChannel == manualUpload)
                && ((item.ManualAssociation != null
                        && item.ManualAssociation.IsActive
                        && item.ManualAssociation.CaseId == caseId)
                    || (item.ManualAssociation == null
                        && context.CaseIntakeLinks.Any(link =>
                            link.IntakeReceiptId == item.Id && link.CaseId == caseId)))
                && item.MailClassificationDecision != null
                && item.MailClassificationDecision.Category == cancellation)
            .Join(
                context.RetainedMailboxMessages.AsNoTracking(),
                receipt => receipt.ExternalReceiptToken,
                message => message.ExternalReceiptToken,
                (receipt, message) => message)
            .OrderByDescending(message => message.ReceivedAtUtc)
            .ThenBy(message => message.Id)
            .Select(message => (Guid?)message.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The search rows, with Triage Cases only when the caller asks for them.
    /// </summary>
    private static IQueryable<SearchRow> SearchRows(PegasusDbContext context, bool includeTriage) =>
        includeTriage ? SearchRowsIncludingTriage(context) : SearchRows(context);

    /// <summary>
    /// Every Case with a Case workflow and every Triage Case: the Case left
    /// joined to its workflow and to its Triage subtype. A Triage Case row takes
    /// its registration from the Triage and its state from the Triage state
    /// code; it has no workflow, so the workflow-only columns are empty.
    /// </summary>
    private static IQueryable<SearchRow> SearchRowsIncludingTriage(PegasusDbContext context) =>
        from caseEntity in context.Set<CaseEntity>().AsNoTracking()
        join workflowCandidate in context.CaseWorkflows.AsNoTracking()
            on caseEntity.Id equals workflowCandidate.CaseId into workflows
        from workflow in workflows.DefaultIfEmpty()
        join triageCandidate in context.Triage.AsNoTracking()
            on caseEntity.Id equals triageCandidate.CaseId into triages
        from triage in triages.DefaultIfEmpty()
        where workflow != null || triage != null
        join principal in context.Set<PrincipalEntity>().AsNoTracking()
            on caseEntity.PrincipalId equals principal.Id
        join receiptCandidate in context.Set<IntakeReceiptEntity>().AsNoTracking()
            on caseEntity.OriginIntakeReceiptId equals receiptCandidate.Id into receipts
        from receipt in receipts.DefaultIfEmpty()
        join draftCandidate in context.Set<InstructionDraftEntity>().AsNoTracking()
            on receipt.Id equals draftCandidate.IntakeReceiptId into drafts
        from draft in drafts.DefaultIfEmpty()
        join confirmedClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimantCandidate.WorkId into confirmedClaimants
        from confirmedClaimant in confirmedClaimants.DefaultIfEmpty()
        join factClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimantCandidate.WorkId into factClaimants
        from factClaimant in factClaimants.DefaultIfEmpty()
        join confirmedClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimNumberCandidate.WorkId into confirmedClaimNumbers
        from confirmedClaimNumber in confirmedClaimNumbers.DefaultIfEmpty()
        join factClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimNumberCandidate.WorkId into factClaimNumbers
        from factClaimNumber in factClaimNumbers.DefaultIfEmpty()
        join confirmedRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedRegistrationCandidate.WorkId into confirmedRegistrations
        from confirmedRegistration in confirmedRegistrations.DefaultIfEmpty()
        join factRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factRegistrationCandidate.WorkId into factRegistrations
        from factRegistration in factRegistrations.DefaultIfEmpty()
        join confirmedMakeCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleMake
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedMakeCandidate.WorkId into confirmedMakes
        from confirmedMake in confirmedMakes.DefaultIfEmpty()
        join factMakeCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleMake
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factMakeCandidate.WorkId into factMakes
        from factMake in factMakes.DefaultIfEmpty()
        join confirmedModelCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleModel
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedModelCandidate.WorkId into confirmedModels
        from confirmedModel in confirmedModels.DefaultIfEmpty()
        join factModelCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleModel
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factModelCandidate.WorkId into factModels
        from factModel in factModels.DefaultIfEmpty()
        select new SearchRow
        {
            CaseId = caseEntity.Id,
            Reference = caseEntity.Reference,
            AuditReference = caseEntity.AuditReference,
            CaseType = caseEntity.Type,
            Principal = principal.Code,
            State = workflow != null ? workflow.State : triage!.State,
            EngineerId = workflow == null ? null : workflow.AssignedEngineerId,
            Registration = triage != null
                ? triage.NormalizedVehicleRegistration
                : confirmedRegistration != null ? (confirmedRegistration.Value == CaseDataFieldValues.ClearedValue ? null : confirmedRegistration.Value) : factRegistration != null ? factRegistration.Value : draft!.VehicleRegistration,
            Claimant = confirmedClaimant != null ? (confirmedClaimant.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimant.Value) : factClaimant != null ? factClaimant.Value : draft!.ClaimantName,
            ClaimNumber = confirmedClaimNumber != null ? (confirmedClaimNumber.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimNumber.Value) : factClaimNumber != null ? factClaimNumber.Value : draft!.ClaimNumber,
            VehicleMake = confirmedMake != null ? (confirmedMake.Value == CaseDataFieldValues.ClearedValue ? null : confirmedMake.Value) : factMake != null ? factMake.Value : draft!.VehicleMake,
            VehicleModel = confirmedModel != null ? (confirmedModel.Value == CaseDataFieldValues.ClearedValue ? null : confirmedModel.Value) : factModel != null ? factModel.Value : draft!.VehicleModel,
            ReceivedAtUtc = caseEntity.CorrectedReceivedAtUtc
                ?? (receipt == null ? caseEntity.CreatedAtUtc : receipt.ReceivedAtUtc),
            ReceivedBeforeChangeAtUtc = caseEntity.CorrectedReceivedAtUtc == null
                ? null
                : receipt == null ? caseEntity.CreatedAtUtc : receipt.ReceivedAtUtc,
            Origin = receipt == null ? "manual" : receipt.SourceChannel,
            CreatedAtUtc = caseEntity.CreatedAtUtc,
            NextChaseAtUtc = workflow == null || workflow.DueWork == null ? null : workflow.DueWork!.NextChaseAtUtc,
            DueBy = workflow == null || workflow.DueWork == null ? null : workflow.DueWork!.DueBy,
            InstructionComplete = caseEntity.InstructionComplete,
            ImagesComplete = caseEntity.ImagesComplete,
            AuditWorkflow = caseEntity.AuditWorkflow,
            HoldReviewOn = workflow == null ? null : workflow.HoldReviewOn,
            HeldAtUtc = workflow == null ? null : workflow.HeldAtUtc,
            StateEnteredAtUtc = workflow == null ? null : workflow.StateEnteredAtUtc,
            HasOpenQuery = workflow != null && workflow.HasOpenQuery,
            IsUrgent = workflow != null && workflow.IsUrgent,
            EditLeaseHolder = workflow == null ? null : workflow.EditLeaseHolder,
            EditLeaseHolderKind = workflow == null ? null : workflow.EditLeaseHolderKind,
            EditLeaseExpiresAtUtc = workflow == null ? null : workflow.EditLeaseExpiresAtUtc,
            WorkflowVersion = workflow == null ? null : workflow.Version,
            Archived = workflow != null && workflow.ArchivedAtUtc != null,
            TriageVersion = triage == null ? null : triage.Version
        };

    /// <summary>
    /// <see cref="SearchRowsIncludingTriage"/> without the make, model and
    /// due-work joins, which the suggestions neither match, order by nor show.
    /// The two change together: an integration test compares what they find.
    /// </summary>
    private static IQueryable<SearchRow> SuggestionRows(PegasusDbContext context) =>
        from caseEntity in context.Set<CaseEntity>().AsNoTracking()
        join workflowCandidate in context.CaseWorkflows.AsNoTracking()
            on caseEntity.Id equals workflowCandidate.CaseId into workflows
        from workflow in workflows.DefaultIfEmpty()
        join triageCandidate in context.Triage.AsNoTracking()
            on caseEntity.Id equals triageCandidate.CaseId into triages
        from triage in triages.DefaultIfEmpty()
        where workflow != null || triage != null
        join principal in context.Set<PrincipalEntity>().AsNoTracking()
            on caseEntity.PrincipalId equals principal.Id
        join receiptCandidate in context.Set<IntakeReceiptEntity>().AsNoTracking()
            on caseEntity.OriginIntakeReceiptId equals receiptCandidate.Id into receipts
        from receipt in receipts.DefaultIfEmpty()
        join draftCandidate in context.Set<InstructionDraftEntity>().AsNoTracking()
            on receipt.Id equals draftCandidate.IntakeReceiptId into drafts
        from draft in drafts.DefaultIfEmpty()
        join confirmedClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimantCandidate.WorkId into confirmedClaimants
        from confirmedClaimant in confirmedClaimants.DefaultIfEmpty()
        join factClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimantCandidate.WorkId into factClaimants
        from factClaimant in factClaimants.DefaultIfEmpty()
        join confirmedClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimNumberCandidate.WorkId into confirmedClaimNumbers
        from confirmedClaimNumber in confirmedClaimNumbers.DefaultIfEmpty()
        join factClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimNumberCandidate.WorkId into factClaimNumbers
        from factClaimNumber in factClaimNumbers.DefaultIfEmpty()
        join confirmedRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedRegistrationCandidate.WorkId into confirmedRegistrations
        from confirmedRegistration in confirmedRegistrations.DefaultIfEmpty()
        join factRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factRegistrationCandidate.WorkId into factRegistrations
        from factRegistration in factRegistrations.DefaultIfEmpty()
        select new SearchRow
        {
            CaseId = caseEntity.Id,
            Reference = caseEntity.Reference,
            AuditReference = caseEntity.AuditReference,
            CaseType = caseEntity.Type,
            Principal = principal.Code,
            State = workflow != null ? workflow.State : triage!.State,
            EngineerId = workflow == null ? null : workflow.AssignedEngineerId,
            Registration = triage != null
                ? triage.NormalizedVehicleRegistration
                : confirmedRegistration != null ? (confirmedRegistration.Value == CaseDataFieldValues.ClearedValue ? null : confirmedRegistration.Value) : factRegistration != null ? factRegistration.Value : draft!.VehicleRegistration,
            Claimant = confirmedClaimant != null ? (confirmedClaimant.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimant.Value) : factClaimant != null ? factClaimant.Value : draft!.ClaimantName,
            ClaimNumber = confirmedClaimNumber != null ? (confirmedClaimNumber.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimNumber.Value) : factClaimNumber != null ? factClaimNumber.Value : draft!.ClaimNumber,
            ReceivedAtUtc = caseEntity.CorrectedReceivedAtUtc
                ?? (receipt == null ? caseEntity.CreatedAtUtc : receipt.ReceivedAtUtc),
            Origin = receipt == null ? "manual" : receipt.SourceChannel,
            AuditWorkflow = caseEntity.AuditWorkflow,
            HasOpenQuery = workflow != null && workflow.HasOpenQuery
        };

    /// <summary>
    /// Every Case with a Case workflow. Each fact reads the Case's accepted
    /// value, as the Case's own sections read it: staff's (none where staff
    /// emptied the box), else the extracted or looked-up one; the
    /// instruction draft answers only where the Case holds neither.
    /// </summary>
    private static IQueryable<SearchRow> SearchRows(PegasusDbContext context) =>
        from workflow in context.CaseWorkflows.AsNoTracking()
        join caseEntity in context.Set<CaseEntity>().AsNoTracking()
            on workflow.CaseId equals caseEntity.Id
        join principal in context.Set<PrincipalEntity>().AsNoTracking()
            on caseEntity.PrincipalId equals principal.Id
        join receiptCandidate in context.Set<IntakeReceiptEntity>().AsNoTracking()
            on caseEntity.OriginIntakeReceiptId equals receiptCandidate.Id into receipts
        from receipt in receipts.DefaultIfEmpty()
        join draftCandidate in context.Set<InstructionDraftEntity>().AsNoTracking()
            on receipt.Id equals draftCandidate.IntakeReceiptId into drafts
        from draft in drafts.DefaultIfEmpty()
        join confirmedClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimantCandidate.WorkId into confirmedClaimants
        from confirmedClaimant in confirmedClaimants.DefaultIfEmpty()
        join factClaimantCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimantName
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimantCandidate.WorkId into factClaimants
        from factClaimant in factClaimants.DefaultIfEmpty()
        join confirmedClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedClaimNumberCandidate.WorkId into confirmedClaimNumbers
        from confirmedClaimNumber in confirmedClaimNumbers.DefaultIfEmpty()
        join factClaimNumberCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.ClaimNumber
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factClaimNumberCandidate.WorkId into factClaimNumbers
        from factClaimNumber in factClaimNumbers.DefaultIfEmpty()
        join confirmedRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedRegistrationCandidate.WorkId into confirmedRegistrations
        from confirmedRegistration in confirmedRegistrations.DefaultIfEmpty()
        join factRegistrationCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factRegistrationCandidate.WorkId into factRegistrations
        from factRegistration in factRegistrations.DefaultIfEmpty()
        join confirmedMakeCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleMake
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedMakeCandidate.WorkId into confirmedMakes
        from confirmedMake in confirmedMakes.DefaultIfEmpty()
        join factMakeCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleMake
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factMakeCandidate.WorkId into factMakes
        from factMake in factMakes.DefaultIfEmpty()
        join confirmedModelCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleModel
                    && item.ValueKind == CaseDataCodes.Confirmed)
            on caseEntity.Id equals confirmedModelCandidate.WorkId into confirmedModels
        from confirmedModel in confirmedModels.DefaultIfEmpty()
        join factModelCandidate in context.CaseDataFields.AsNoTracking()
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleModel
                    && item.ValueKind == CaseDataCodes.Fact)
            on caseEntity.Id equals factModelCandidate.WorkId into factModels
        from factModel in factModels.DefaultIfEmpty()
        select new SearchRow
        {
            CaseId = caseEntity.Id,
            Reference = caseEntity.Reference,
            AuditReference = caseEntity.AuditReference,
            CaseType = caseEntity.Type,
            Principal = principal.Code,
            State = workflow.State,
            EngineerId = workflow.AssignedEngineerId,
            Registration = confirmedRegistration != null ? (confirmedRegistration.Value == CaseDataFieldValues.ClearedValue ? null : confirmedRegistration.Value) : factRegistration != null ? factRegistration.Value : draft!.VehicleRegistration,
            Claimant = confirmedClaimant != null ? (confirmedClaimant.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimant.Value) : factClaimant != null ? factClaimant.Value : draft!.ClaimantName,
            ClaimNumber = confirmedClaimNumber != null ? (confirmedClaimNumber.Value == CaseDataFieldValues.ClearedValue ? null : confirmedClaimNumber.Value) : factClaimNumber != null ? factClaimNumber.Value : draft!.ClaimNumber,
            VehicleMake = confirmedMake != null ? (confirmedMake.Value == CaseDataFieldValues.ClearedValue ? null : confirmedMake.Value) : factMake != null ? factMake.Value : draft!.VehicleMake,
            VehicleModel = confirmedModel != null ? (confirmedModel.Value == CaseDataFieldValues.ClearedValue ? null : confirmedModel.Value) : factModel != null ? factModel.Value : draft!.VehicleModel,
            ReceivedAtUtc = caseEntity.CorrectedReceivedAtUtc
                ?? (receipt == null ? caseEntity.CreatedAtUtc : receipt.ReceivedAtUtc),
            ReceivedBeforeChangeAtUtc = caseEntity.CorrectedReceivedAtUtc == null
                ? null
                : receipt == null ? caseEntity.CreatedAtUtc : receipt.ReceivedAtUtc,
            Origin = receipt == null ? "manual" : receipt.SourceChannel,
            CreatedAtUtc = caseEntity.CreatedAtUtc,
            NextChaseAtUtc = workflow.DueWork == null ? null : workflow.DueWork!.NextChaseAtUtc,
            DueBy = workflow.DueWork == null ? null : workflow.DueWork!.DueBy,
            InstructionComplete = caseEntity.InstructionComplete,
            ImagesComplete = caseEntity.ImagesComplete,
            AuditWorkflow = caseEntity.AuditWorkflow,
            HoldReviewOn = workflow.HoldReviewOn,
            HeldAtUtc = workflow.HeldAtUtc,
            StateEnteredAtUtc = workflow.StateEnteredAtUtc,
            HasOpenQuery = workflow.HasOpenQuery,
            IsUrgent = workflow.IsUrgent,
            EditLeaseHolder = workflow.EditLeaseHolder,
            EditLeaseHolderKind = workflow.EditLeaseHolderKind,
            EditLeaseExpiresAtUtc = workflow.EditLeaseExpiresAtUtc,
            WorkflowVersion = workflow.Version,
            Archived = workflow.ArchivedAtUtc != null
        };

    internal static async Task<IReadOnlyList<CaseDocument>> ReadDocumentsAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        // The Case's own documents: what is kept in a subfolder is listed only
        // in the space it belongs to.
        var documentEntities = await context.Set<CaseDocumentEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && item.CustodySubfolder == null)
            .OrderBy(item => item.Id)
            .Take(500)
            .ToArrayAsync(cancellationToken);
        return await MapDocumentsAsync(context, caseId, documentEntities, cancellationToken);
    }

    /// <summary>
    /// The keyset-paged sibling of <see cref="ReadDocumentsAsync"/>:
    /// newest occurrence first, then
    /// occurrence id. The row unit is the occurrence, so a document with
    /// more occurrences than the caller's limit still enumerates every one
    /// across consecutive pages — a document-unit page cannot split one
    /// document's occurrences. Each row carries exactly the version its
    /// occurrence names; no occurrence or version set is ever materialized.
    /// </summary>
    public async Task<IReadOnlyList<CaseDocumentPageItem>> ListDocumentsByCursorAsync(
        Guid caseId,
        DateTimeOffset? afterRecordedAtUtc,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Set<DocumentOccurrenceEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .OfCaseDocuments(context);
        if (afterId is { } id)
        {
            var afterValue = afterRecordedAtUtc!.Value;
            query = query.Where(item =>
                item.RecordedAtUtc < afterValue
                || (item.RecordedAtUtc == afterValue && item.Id < id));
        }

        var occurrences = await query
            .OrderByDescending(item => item.RecordedAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(fetchCount)
            .ToArrayAsync(cancellationToken);
        if (occurrences.Length == 0)
        {
            return [];
        }

        var versionIds = occurrences.Select(item => item.VersionId).ToArray();
        var versionsById = (await context.Set<DocumentVersionEntity>()
                .AsNoTracking()
                .Where(item => versionIds.Contains(item.Id))
                .ToArrayAsync(cancellationToken))
            .ToDictionary(item => item.Id);

        // The paged document list is the file table, not the Images tab: it
        // draws no chips, so it does not pay for the tag read.
        return occurrences.Select(item => new CaseDocumentPageItem(
                MapOccurrence(item, []),
                versionsById.TryGetValue(item.VersionId, out var version)
                    ? MapVersion(version)
                    : throw new InvalidOperationException(
                        $"Document version {item.VersionId:D} named by occurrence {item.Id:D} does not exist.")))
            .ToArray();
    }

    /// <summary>
    /// The shared document-projection tail of <see cref="ReadDocumentsAsync"/>:
    /// given the case's document rows in the caller's own order,
    /// reads their occurrences and versions and maps them into <see
    /// cref="CaseDocument"/> without re-choosing which documents or what
    /// order.
    /// </summary>
    private static async Task<IReadOnlyList<CaseDocument>> MapDocumentsAsync(
        PegasusDbContext context,
        Guid caseId,
        CaseDocumentEntity[] documentEntities,
        CancellationToken cancellationToken)
    {
        if (documentEntities.Length == 0)
        {
            return [];
        }

        var documentIds = documentEntities.Select(item => item.Id).ToArray();
        var occurrences = await context.Set<DocumentOccurrenceEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == caseId && documentIds.Contains(item.DocumentId))
            .OrderBy(item => item.RecordedAtUtc)
            .ThenBy(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var versions = await context.Set<DocumentVersionEntity>()
            .AsNoTracking()
            .Where(item => documentIds.Contains(item.DocumentId))
            .OrderByDescending(item => item.Version)
            .ThenBy(item => item.Id)
            .ToArrayAsync(cancellationToken);

        // The image tags each occurrence wears, read with the occurrences
        // rather than per tile: the Files section draws every image's chips in
        // one pass.
        var occurrenceIds = occurrences.Select(item => item.Id).ToArray();
        var tagRows = await (
                from assignment in context.Set<DocumentOccurrenceTagEntity>().AsNoTracking()
                join tag in context.Set<ImageTagEntity>().AsNoTracking()
                    on assignment.TagId equals tag.Id
                where occurrenceIds.Contains(assignment.OccurrenceId)
                orderby tag.IsBuiltIn descending, tag.Name
                select new
                {
                    assignment.OccurrenceId,
                    tag.Id,
                    tag.Name,
                    tag.Colour,
                    tag.IsBuiltIn,
                    assignment.AppliedAtUtc
                })
            .ToArrayAsync(cancellationToken);
        var tagsByOccurrence = tagRows
            .GroupBy(row => row.OccurrenceId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<ImageTagAssignment>)[.. group.Select(row =>
                    new ImageTagAssignment(
                        row.Id,
                        row.Name,
                        Enum.Parse<ImageTagColour>(row.Colour),
                        row.IsBuiltIn,
                        row.AppliedAtUtc))]);

        // Grouped once, in the order each read already fixed, rather than
        // filtered again for every document.
        var occurrencesByDocument = occurrences.ToLookup(item => item.DocumentId);
        var versionsByDocument = versions.ToLookup(item => item.DocumentId);
        return documentEntities.Select(document => new CaseDocument(
                document.Id,
                caseId,
                occurrencesByDocument[document.Id]
                    .Select(item => MapOccurrence(
                        item,
                        tagsByOccurrence.GetValueOrDefault(item.Id, [])))
                    .ToArray(),
                versionsByDocument[document.Id].Select(MapVersion).ToArray()))
            .ToArray();
    }

    private static DocumentOccurrence MapOccurrence(
        DocumentOccurrenceEntity item,
        IReadOnlyList<ImageTagAssignment> tags) => new(
        item.Id,
        item.CaseId,
        item.DocumentId,
        item.VersionId,
        item.SemanticRole,
        item.Source,
        item.SourceOccurrenceIdentity,
        item.RecordedAtUtc,
        tags);

    private static DocumentVersion MapVersion(DocumentVersionEntity item) => new(
        item.Id,
        item.DocumentId,
        item.Version,
        item.FileName,
        item.MediaType,
        item.ContentLength,
        item.Sha256,
        item.CustodyStatus,
        item.CreatedAtUtc,
        item.CreatedBy,
        item.IsCurrent,
        item.IsLogicallyRemoved,
        item.RemovalReason,
        item.IsRecognisedEstimate,
        item.RecognisedEstimateProvider);

    /// <summary>
    /// The keyset-paged read of the whole timeline, notes included:
    /// newest event first, then entry id.
    /// </summary>
    public async Task<IReadOnlyList<CaseHistoryEntry>> ListHistoryByCursorAsync(
        Guid caseId,
        DateTimeOffset? afterOccurredAtUtc,
        Guid? afterId,
        int fetchCount,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = TimelineRows(context, caseId).AsNoTracking();
        if (afterId is { } id)
        {
            var afterValue = afterOccurredAtUtc!.Value;
            rows = rows.Where(item =>
                item.OccurredAtUtc < afterValue
                || (item.OccurredAtUtc == afterValue && item.Id < id));
        }

        var entities = await rows
            .OrderByDescending(item => item.OccurredAtUtc)
            .ThenByDescending(item => item.Id)
            .Take(fetchCount)
            .ToArrayAsync(cancellationToken);
        return entities.Select(MapHistoryEntry).ToArray();
    }

    private static IEnumerable<CaseGuidanceEntry> ReadGuidance(CaseWorkflowEventEntity item)
    {
        if (string.IsNullOrWhiteSpace(item.ResultJson))
        {
            yield break;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(item.ResultJson);
        }
        catch (JsonException)
        {
            yield break;
        }
        using (document)
        {
            if (!document.RootElement.TryGetProperty("guidance", out var guidance)
                || guidance.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }
            foreach (var applied in guidance.EnumerateArray())
            {
                if (!applied.TryGetProperty("eventType", out var eventType)
                    || !applied.TryGetProperty("organizationName", out var organizationName)
                    || !applied.TryGetProperty("text", out var text)
                    || !applied.TryGetProperty("templateVersion", out var templateVersion)
                    || string.IsNullOrWhiteSpace(eventType.GetString())
                    || string.IsNullOrWhiteSpace(organizationName.GetString())
                    || string.IsNullOrWhiteSpace(text.GetString()))
                {
                    continue;
                }
                yield return new CaseGuidanceEntry(eventType.GetString()!, organizationName.GetString()!, templateVersion.GetInt64(), text.GetString()!);
            }
        }
    }

    private static CaseHistoryEntry MapHistoryEntry(CaseWorkflowEventEntity item) => new(
        item.EventType,
        item.ActorSubjectId,
        item.ActorKind,
        item.OccurredAtUtc,
        item.Reason,
        item.BeforeVersion,
        item.AfterVersion)
    {
        EntryId = item.Id,
        ViaConnector = item.ViaConnector,
        Guidance = ReadGuidance(item).ToArray()
    };

    private static CaseSearchItem MapSearchItem(SearchRow item, DateTimeOffset now) => new(
        item.CaseId,
        item.Reference,
        item.AuditReference,
        CaseTypeCodes.Parse(item.CaseType),
        item.Principal,
        LifecycleStateOf(item.CaseType, item.State),
        item.EngineerId,
        item.Registration,
        item.Claimant,
        item.ClaimNumber,
        item.ReceivedAtUtc,
        item.Origin,
        item.CreatedAtUtc,
        CaseDuePolicy.DueAt(item.NextChaseAtUtc, item.DueBy),
        item.VehicleMake,
        item.VehicleModel)
    {
        InstructionComplete = item.InstructionComplete,
        ImagesComplete = item.ImagesComplete,
        ReceivedBeforeChangeAtUtc = item.ReceivedBeforeChangeAtUtc,
        AuditWorkflow = PrincipalAuditWorkflowPolicy.Parse(item.AuditWorkflow),
        HoldReviewOn = item.HoldReviewOn,
        HeldAtUtc = item.HeldAtUtc,
        StateEnteredAtUtc = item.StateEnteredAtUtc,
        HasOpenQuery = item.HasOpenQuery,
        IsUrgent = item.IsUrgent,
        EditingStaffId = EditingStaffId(item, now),
        TriageState = TriageStateOf(item.CaseType, item.State),
        WorkflowVersion = item.WorkflowVersion,
        Archived = item.Archived,
        TriageVersion = item.TriageVersion
    };

    // A Triage Case has no Case lifecycle state; its search row carries the
    // Triage state instead.
    private static CaseLifecycleState LifecycleStateOf(string caseType, string state) =>
        caseType == CaseTypeCodes.Triage ? default : Enum.Parse<CaseLifecycleState>(state);

    private static Pegasus.Core.Triage.TriageState? TriageStateOf(string caseType, string state) =>
        caseType == CaseTypeCodes.Triage
            ? (Pegasus.Core.Triage.TriageState?)EfTriageStore.ParseState(state)
            : null;

    /// <summary>
    /// The staff holder of a live lease, by <see cref="ResolveActiveLease"/>'s
    /// rule; an automation holder or a lapsed lease is nobody editing.
    /// </summary>
    private static Guid? EditingStaffId(SearchRow item, DateTimeOffset now) =>
        item.EditLeaseHolder is { } holder
            && item.EditLeaseExpiresAtUtc is { } expiresAtUtc
            && CaseEditAuthority.IsHeld(expiresAtUtc, now)
            && CaseMutationGuard.RetainedHolderKind(item.EditLeaseHolderKind) == ActorKind.Staff
            && Guid.TryParse(holder, out var staffId)
                ? staffId
                : null;

    private static CaseWorkflowRecord MapWorkflow(CaseWorkflowEntity entity)
    {
        var workflow = new CaseWorkflowRecord(
            entity.CaseId,
            new CaseIdentity(
                entity.CaseId,
                entity.Case.Principal.Code,
                entity.Case.Year,
                entity.Case.Sequence,
                entity.Case.Reference,
                entity.Case.AuditReference),
            Enum.Parse<CaseLifecycleState>(entity.State),
            entity.AssignedEngineerId,
            entity.ReportApproval is null
                ? null
                : new ReportApprovalEvidence(
                    entity.ReportApproval.Id,
                    entity.ReportApproval.ArtifactIdentity,
                    entity.ReportApproval.ArtifactSha256,
                    MapStaffActor(
                        entity.ReportApproval.ApprovedByKind,
                        entity.ReportApproval.ApprovedBySubjectId,
                        entity.ReportApproval.ApprovedByRolesJson),
                    entity.ReportApproval.ApprovedAtUtc),
            entity.ReportSentEvidence is null ? null : MapLinkedEvidence(entity.ReportSentEvidence),
            entity.DueWork is null
                ? null
                : new CaseDueWork(
                    entity.DueWork.CaseId,
                    entity.Case.Reference,
                    entity.DueWork.MissingMaterialReason,
                    entity.DueWork.DueBy,
                    Enum.Parse<CaseDueWorkState>(entity.DueWork.State),
                    entity.DueWork.NextChaseAtUtc,
                    entity.DueWork.HeldAtUtc,
                    entity.DueWork.RemainingChaseIntervalTicks is null
                        ? null
                        : TimeSpan.FromTicks(entity.DueWork.RemainingChaseIntervalTicks.Value),
                    entity.DueWork.MostRecentChannel,
                    entity.DueWork.MostRecentOutcome,
                    entity.DueWork.MostRecentNote,
                    entity.DueWork.Version),
            entity.ClosureOutcome is null
                ? null
                : Enum.Parse<CaseClosureOutcome>(entity.ClosureOutcome),
            entity.OriginalCaseId,
            entity.ReplacementCaseId,
            entity.Version)
        {
            SignOffEngineerId = entity.SignOffEngineerId,
            CaseType = CaseTypeCodes.Parse(entity.Case.Type),
            AuditWorkflow = PrincipalAuditWorkflowPolicy.Parse(entity.Case.AuditWorkflow),
            GarageAuthorisedAtUtc = entity.GarageAuthorisedAtUtc,
            // The hold, which the ribbon's chip and the Next action state.
            HeldAtUtc = entity.HeldAtUtc,
            HoldReviewOn = entity.HoldReviewOn,
            HoldReason = entity.HoldReason,
            HoldAwaitsRepairInvoice = entity.HoldAwaitsRepairInvoice,
            HasOpenQuery = entity.HasOpenQuery,
            IsUrgent = entity.IsUrgent
        };
        if (entity.ArchivedAtUtc is null)
        {
            if (entity.ArchivedByKind is not null
                || entity.ArchivedBySubjectId is not null
                || entity.ArchivedByRolesJson is not null
                || entity.ArchiveReason is not null)
            {
                throw new InvalidDataException("Case archive metadata is incomplete.");
            }

            return workflow;
        }
        if (entity.ArchivedByKind is null
            || entity.ArchivedBySubjectId is null
            || entity.ArchivedByRolesJson is null
            || entity.ArchiveReason is null)
        {
            throw new InvalidDataException("Case archive metadata is incomplete.");
        }

        return workflow with
        {
            Archive = new(
                entity.ArchivedAtUtc.Value,
                MapStaffActor(
                    entity.ArchivedByKind,
                    entity.ArchivedBySubjectId,
                    entity.ArchivedByRolesJson),
                entity.ArchiveReason)
        };
    }

    private static ApprovedMailboxReportSentEvidence? MapLinkedEvidence(
        CaseReportSentEvidenceEntity entity)
    {
        if (string.Equals(entity.DiscoveredByKind, "LegacyUnverified", StringComparison.Ordinal))
        {
            return null;
        }
        if (entity.LinkedAtUtc is not { } linkedAtUtc
            || entity.LinkedByKind is null
            || entity.LinkedBySubjectId is null
            || entity.LinkedByRolesJson is null)
        {
            throw new InvalidDataException(
                "Case report-sent evidence is missing its authoritative link metadata.");
        }

        return new(
            entity.Id,
            entity.MailboxIdentity,
            entity.SentFolderIdentity,
            entity.ImmutableItemIdentity,
            entity.InternetMessageIdentity,
            entity.ConversationIdentity,
            entity.ReplyChainIdentity,
            entity.SourceOccurrenceIdentity,
            entity.SourceSha256,
            entity.MimeSha256,
            entity.SentAtUtc,
            entity.DiscoveredAtUtc,
            MapDiscoveryActor(entity.DiscoveredByKind, entity.DiscoveredBySubjectId),
            linkedAtUtc,
            MapLinkActor(entity.LinkedByKind, entity.LinkedBySubjectId, entity.LinkedByRolesJson));
    }

    private static RetainedApprovedMailboxReportSentEvidence MapRetainedEvidence(
        CaseReportSentEvidenceEntity entity) => new(
        entity.Id,
        entity.MailboxIdentity,
        entity.SentFolderIdentity,
        entity.ImmutableItemIdentity,
        entity.InternetMessageIdentity,
        entity.ConversationIdentity,
        entity.ReplyChainIdentity,
        entity.SourceOccurrenceIdentity,
        entity.SourceSha256,
        entity.MimeSha256,
        entity.SentAtUtc,
        entity.DiscoveredAtUtc,
        MapDiscoveryActor(entity.DiscoveredByKind, entity.DiscoveredBySubjectId));

    private static ActionActor MapLinkActor(string kind, string subjectId, string rolesJson)
    {
        if (kind == nameof(ActorKind.SystemWorker))
        {
            var roles = JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? [];
            if (roles.Length != 0)
            {
                throw new InvalidDataException(
                    "System-worker report-evidence linkage cannot contain staff roles.");
            }

            return ActionActor.SystemWorker(subjectId);
        }

        return MapStaffActor(kind, subjectId, rolesJson);
    }

    /// <summary>
    /// A staff member or the Automation Actor: both perform casework,
    /// so an approval, archive or link either recorded reads back.
    /// </summary>
    private static ActionActor MapStaffActor(string kind, string subjectId, string rolesJson)
    {
        if (kind == nameof(ActorKind.Automation) && !string.IsNullOrWhiteSpace(subjectId))
        {
            return ActionActor.Automation(subjectId);
        }
        if (kind != nameof(ActorKind.Staff)
            || !Guid.TryParse(subjectId, out var staffId)
            || staffId == Guid.Empty)
        {
            throw new InvalidDataException("Case evidence contains an unsupported staff actor.");
        }

        return ActionActor.Staff(
            staffId,
            JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? []);
    }

    private static ActionActor MapDiscoveryActor(string kind, string subjectId) => kind switch
    {
        nameof(ActorKind.SystemWorker) => ActionActor.SystemWorker(subjectId),
        _ => throw new InvalidDataException(
            "Case report-sent evidence contains an unsupported discovery actor.")
    };


    private sealed class SearchRow
    {
        public Guid CaseId { get; init; }
        public required string Reference { get; init; }
        public string? AuditReference { get; init; }
        public required string CaseType { get; init; }
        public required string Principal { get; init; }
        public required string State { get; init; }
        public Guid? EngineerId { get; init; }
        public string? Registration { get; init; }
        public string? Claimant { get; init; }
        public string? ClaimNumber { get; init; }
        public DateTimeOffset ReceivedAtUtc { get; init; }
        public DateTimeOffset? ReceivedBeforeChangeAtUtc { get; init; }
        public required string Origin { get; init; }
        public DateTimeOffset CreatedAtUtc { get; init; }
        public DateTimeOffset? NextChaseAtUtc { get; init; }
        public DateOnly? DueBy { get; init; }
        public string? VehicleMake { get; init; }
        public string? VehicleModel { get; init; }
        public bool InstructionComplete { get; init; }
        public bool ImagesComplete { get; init; }
        public required string AuditWorkflow { get; init; }
        public DateOnly? HoldReviewOn { get; init; }
        public DateTimeOffset? HeldAtUtc { get; init; }
        public DateTimeOffset? StateEnteredAtUtc { get; init; }
        public bool HasOpenQuery { get; init; }
        public bool IsUrgent { get; init; }
        public string? EditLeaseHolder { get; init; }
        public string? EditLeaseHolderKind { get; init; }
        public DateTimeOffset? EditLeaseExpiresAtUtc { get; init; }
        public long? WorkflowVersion { get; init; }
        public bool Archived { get; init; }
        public long? TriageVersion { get; init; }
    }
}
