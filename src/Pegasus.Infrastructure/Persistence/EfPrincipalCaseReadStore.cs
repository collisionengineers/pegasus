using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// SQL-backed <see cref="IPrincipalCaseReadStore"/>. Paging selects eligible
/// Case keys first with no JSON, then projects only that page's Cases and
/// their chosen sent generations in bounded set reads while re-applying
/// eligibility.
/// </summary>
internal sealed class EfPrincipalCaseReadStore(
    IDbContextFactory<PegasusDbContext> contextFactory)
    : IPrincipalCaseReadStore
{
    private static readonly string CreatedInErrorState = nameof(CaseLifecycleState.CreatedInError);
    private static readonly string SourceEmailUnlinkedState = nameof(CaseLifecycleState.SourceEmailUnlinked);

    private static readonly string[] ExcludedWorkflowStates =
        PrincipalCaseReadPolicy.ExcludedWorkflowStates
            .Select(state => state.ToString())
            .ToArray();

    private static readonly string[] CaseFieldNames =
    [
        CaseDataFieldNames.ClaimNumber,
        CaseDataFieldNames.VehicleRegistration
    ];

    private const string PageKeysSql = """
        SELECT TOP (@take) [c].[Id] AS [CaseId], [c].[CreatedAtUtc]
        FROM [Cases] AS [c]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE [c].[PrincipalId] = @principalId
            AND [c].[Type] <> @triageType
            AND [w].[State] NOT IN (@createdInErrorState, @sourceEmailUnlinkedState)
            AND (
                @afterId IS NULL
                OR [c].[CreatedAtUtc] > @afterCreatedAtUtc
                OR ([c].[CreatedAtUtc] = @afterCreatedAtUtc AND [c].[Id] > @afterId)
            )
        ORDER BY [c].[CreatedAtUtc] ASC, [c].[Id] ASC
        """;

    private const string PageKeysSinceSql = $"""
        SELECT TOP (@take) [c].[Id] AS [CaseId], [c].[CreatedAtUtc]
        FROM [Cases] AS [c]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE [c].[PrincipalId] = @principalId
            AND [c].[Type] <> @triageType
            AND [w].[State] NOT IN (@createdInErrorState, @sourceEmailUnlinkedState)
            AND (
                @afterId IS NULL
                OR [c].[CreatedAtUtc] > @afterCreatedAtUtc
                OR ([c].[CreatedAtUtc] = @afterCreatedAtUtc AND [c].[Id] > @afterId)
            )
            AND (
                [c].[CreatedAtUtc] >= @sinceUtc
                OR [w].[StateEnteredAtUtc] >= @sinceUtc
                OR EXISTS (
                    SELECT 1
                    FROM ({ReportSends.AllSql}) AS [rs]
                    WHERE [rs].[CaseId] = [c].[Id]
                        AND [rs].[RecordedAtUtc] >= @sinceUtc
                )
                OR EXISTS (
                    SELECT 1
                    FROM [CaseDeclaredReportSends] AS [d]
                    INNER JOIN [CaseWorks] AS [cw] ON [cw].[Id] = [d].[WorkId]
                    INNER JOIN [CaseReportGenerations] AS [dg]
                        ON [dg].[Id] = [d].[GenerationId] AND [dg].[WorkId] = [d].[WorkId]
                    WHERE [cw].[CaseId] = [c].[Id]
                        AND [dg].[IsInitial] = CAST(0 AS bit)
                        AND [d].[UndoneAtUtc] >= @sinceUtc
                )
            )
        ORDER BY [c].[CreatedAtUtc] ASC, [c].[Id] ASC
        """;

    public async Task<KeysetPage<PrincipalCaseRead>> ListAsync(
        Guid principalId,
        DateTimeOffset? sinceUtc,
        KeysetPosition? after,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

        var sql = sinceUtc.HasValue ? PageKeysSinceSql : PageKeysSql;
        object[] parameters = sinceUtc is { } since
            ? [
                new SqlParameter("@take", SqlDbType.Int) { Value = limit + 1 },
                new SqlParameter("@principalId", SqlDbType.UniqueIdentifier) { Value = principalId },
                new SqlParameter("@triageType", SqlDbType.NVarChar, 40) { Value = CaseTypeCodes.Triage },
                new SqlParameter("@createdInErrorState", SqlDbType.NVarChar, 40) { Value = CreatedInErrorState },
                new SqlParameter("@sourceEmailUnlinkedState", SqlDbType.NVarChar, 40) { Value = SourceEmailUnlinkedState },
                new SqlParameter("@afterId", SqlDbType.UniqueIdentifier) { Value = (object?)after?.Id ?? DBNull.Value },
                new SqlParameter("@afterCreatedAtUtc", SqlDbType.DateTimeOffset) { Value = (object?)after?.SortKey ?? DBNull.Value },
                new SqlParameter("@sinceUtc", SqlDbType.DateTimeOffset) { Value = since }
            ]
            : [
                new SqlParameter("@take", SqlDbType.Int) { Value = limit + 1 },
                new SqlParameter("@principalId", SqlDbType.UniqueIdentifier) { Value = principalId },
                new SqlParameter("@triageType", SqlDbType.NVarChar, 40) { Value = CaseTypeCodes.Triage },
                new SqlParameter("@createdInErrorState", SqlDbType.NVarChar, 40) { Value = CreatedInErrorState },
                new SqlParameter("@sourceEmailUnlinkedState", SqlDbType.NVarChar, 40) { Value = SourceEmailUnlinkedState },
                new SqlParameter("@afterId", SqlDbType.UniqueIdentifier) { Value = (object?)after?.Id ?? DBNull.Value },
                new SqlParameter("@afterCreatedAtUtc", SqlDbType.DateTimeOffset) { Value = (object?)after?.SortKey ?? DBNull.Value }
            ];

        var keys = await db.Database.SqlQueryRaw<CaseKeyRow>(sql, parameters)
            .ToListAsync(cancellationToken);
        if (keys.Count == 0)
        {
            return new KeysetPage<PrincipalCaseRead>([], null);
        }

        var hasMore = keys.Count > limit;
        var pageKeys = hasMore ? keys.GetRange(0, limit) : keys;
        var next = hasMore
            ? new KeysetPosition(pageKeys[^1].CreatedAtUtc, pageKeys[^1].CaseId)
            : null;

        var orderedIds = pageKeys.Select(key => key.CaseId).ToArray();
        var items = await ReadCasesAsync(db, principalId, orderedIds, cancellationToken);
        return new KeysetPage<PrincipalCaseRead>(items, next);
    }

    public async Task<PrincipalCaseRead?> GetByReferenceAsync(
        Guid principalId,
        string reference,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);

        var caseId = await (
            from @case in db.Cases.AsNoTracking()
            join workflow in db.CaseWorkflows.AsNoTracking() on @case.Id equals workflow.CaseId
            where @case.PrincipalId == principalId
                && @case.Type != CaseTypeCodes.Triage
                && !ExcludedWorkflowStates.Contains(workflow.State)
                && (@case.Reference == reference || @case.AuditReference == reference)
            select (Guid?)@case.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (caseId is null)
        {
            return null;
        }

        var items = await ReadCasesAsync(db, principalId, [caseId.Value], cancellationToken);
        return items.Count == 0 ? null : items[0];
    }

    private static async Task<List<PrincipalCaseRead>> ReadCasesAsync(
        PegasusDbContext db,
        Guid principalId,
        Guid[] orderedCaseIds,
        CancellationToken cancellationToken)
    {
        var requestedIds = orderedCaseIds.ToHashSet();
        var headers = await (
            from @case in db.Cases.AsNoTracking()
            join workflow in db.CaseWorkflows.AsNoTracking() on @case.Id equals workflow.CaseId
            where EF.Parameter(requestedIds).Contains(@case.Id)
                && @case.PrincipalId == principalId
                && @case.Type != CaseTypeCodes.Triage
                && !ExcludedWorkflowStates.Contains(workflow.State)
            select new CaseHeaderRow(
                @case.Id,
                @case.Reference,
                @case.Type,
                @case.CreatedAtUtc,
                workflow.StateEnteredAtUtc,
                workflow.ClosureOutcome))
            .ToListAsync(cancellationToken);
        if (headers.Count == 0)
        {
            return [];
        }

        var headerById = headers.ToDictionary(row => row.CaseId);
        var eligibleIds = headerById.Keys.ToHashSet();

        // Primary work holds the Case's accepted claim number and vehicle registration
        // (WorkId == Cases.Id), using the Case list's accepted-value semantics.
        var fieldRows = await db.CaseDataFields.AsNoTracking()
            .Where(field => CaseFieldNames.Contains(field.FieldName)
                && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                && EF.Parameter(eligibleIds).Contains(field.WorkId))
            .ToListAsync(cancellationToken);
        var fieldsByCase = fieldRows
            .GroupBy(field => field.WorkId)
            .ToDictionary(
                group => group.Key,
                group =>
                {
                    var list = group.ToList();
                    return (
                        ClaimNumber: CaseDataFieldValues.Accepted(list, CaseDataFieldNames.ClaimNumber),
                        VehicleRegistration: CaseDataFieldValues.Accepted(list, CaseDataFieldNames.VehicleRegistration));
                });

        var workKinds = await db.CaseWorks.AsNoTracking()
            .Where(work => EF.Parameter(eligibleIds).Contains(work.CaseId))
            .Select(work => new { work.Id, work.Kind })
            .ToDictionaryAsync(work => work.Id, work => CaseWorkKinds.Parse(work.Kind), cancellationToken);

        var sends = await ReportSends.All(db)
            .Where(send => EF.Parameter(eligibleIds).Contains(send.CaseId))
            .ToListAsync(cancellationToken);

        var latestSendRecordedByCase = sends
            .GroupBy(send => send.CaseId)
            .ToDictionary(
                group => group.Key,
                group => group.Max(send => send.RecordedAtUtc));

        var latestUndoneByCase = await (
            from declaration in db.CaseDeclaredReportSends.AsNoTracking()
            join work in db.CaseWorks.AsNoTracking() on declaration.WorkId equals work.Id
            join generation in db.Set<CaseReportGenerationEntity>().AsNoTracking()
                on new { Id = declaration.GenerationId, declaration.WorkId }
                equals new { generation.Id, generation.WorkId }
            where declaration.UndoneAtUtc != null
                && !generation.IsInitial
                && EF.Parameter(eligibleIds).Contains(work.CaseId)
            group declaration.UndoneAtUtc by work.CaseId into grouped
            select new { CaseId = grouped.Key, LatestUndoneAtUtc = grouped.Max() })
            .ToDictionaryAsync(
                item => item.CaseId,
                item => item.LatestUndoneAtUtc!.Value,
                cancellationToken);

        // One report per work that has a counted send: latest by (SentAtUtc, SendId),
        // ordered primary work first on each Case.
        var latestSendsByCase = sends
            .GroupBy(send => send.WorkId)
            .Select(group => group
                .OrderBy(send => send.SentAtUtc)
                .ThenBy(send => send.SendId)
                .Last())
            .GroupBy(send => send.CaseId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(send => workKinds[send.WorkId] == CaseWorkKind.Primary ? 0 : 1)
                    .ToList());

        var chosenGenerationIds = latestSendsByCase.Values
            .SelectMany(list => list)
            .Select(send => send.GenerationId)
            .ToHashSet();

        // Re-apply eligibility in the figure-reading statement too, so a Case
        // corrected between reads never has its frozen figures returned.
        var figuresByGeneration = chosenGenerationIds.Count == 0
            ? new Dictionary<Guid, FrozenPrincipalReportSnapshotValues>()
            : (await FrozenReportSnapshot.ReadAsync(
                from generation in db.Set<CaseReportGenerationEntity>().AsNoTracking()
                join @case in db.Cases.AsNoTracking() on generation.CaseId equals @case.Id
                join workflow in db.CaseWorkflows.AsNoTracking() on @case.Id equals workflow.CaseId
                where EF.Parameter(chosenGenerationIds).Contains(generation.Id)
                    && @case.PrincipalId == principalId
                    && @case.Type != CaseTypeCodes.Triage
                    && !ExcludedWorkflowStates.Contains(workflow.State)
                select new SnapshotFigureRow
                {
                    GenerationId = generation.Id,
                    OurReference = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.OurReferencePath),
                    Outcome = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.OutcomePath),
                    PanelLabour = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedPanelLabourPath),
                    PaintLabour = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedPaintLabourPath),
                    Materials = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedMaterialsPath),
                    Parts = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedPartsPath),
                    Specialist = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedSpecialistPath),
                    Net = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedNetPath),
                    Vat = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedVatPath),
                    Gross = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.PrintedGrossPath),
                    EngineerValue = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.EngineerValuePath),
                    SalvageCategory = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.SalvageCategoryPath),
                    SalvageValue = SqlJson.Value(generation.SnapshotJson, FrozenReportSnapshot.SalvageValuePath)
                },
                cancellationToken))
                .ToDictionary(
                    row => row.GenerationId,
                    row => new FrozenPrincipalReportSnapshotValues(
                        row.GenerationId,
                        row.OurReference,
                        row.Outcome,
                        row.PanelLabour,
                        row.PaintLabour,
                        row.Materials,
                        row.Parts,
                        row.Specialist,
                        row.Net,
                        row.Vat,
                        row.Gross,
                        row.EngineerValue,
                        row.SalvageCategory,
                        row.SalvageValue));

        var result = new List<PrincipalCaseRead>(headers.Count);
        foreach (var caseId in orderedCaseIds)
        {
            if (!headerById.TryGetValue(caseId, out var header))
            {
                continue;
            }

            var caseType = CaseTypeCodes.Parse(header.Type);
            var closureOutcome = header.ClosureOutcome is null
                ? (CaseClosureOutcome?)null
                : Enum.Parse<CaseClosureOutcome>(header.ClosureOutcome);

            var reports = new List<PrincipalCaseReportRead>();
            var caseStillEligible = true;
            if (latestSendsByCase.TryGetValue(caseId, out var caseSends))
            {
                foreach (var send in caseSends)
                {
                    if (!figuresByGeneration.TryGetValue(send.GenerationId, out var snapshot))
                    {
                        caseStillEligible = false;
                        break;
                    }

                    reports.Add(PrincipalCaseReadPolicy.MapReport(
                        caseType,
                        workKinds[send.WorkId],
                        send.SentAtUtc,
                        snapshot));
                }
            }

            if (!caseStillEligible)
            {
                continue;
            }

            var hasFields = fieldsByCase.TryGetValue(caseId, out var caseFields);
            var latestSendRecorded = latestSendRecordedByCase.TryGetValue(caseId, out var recordedAt)
                ? recordedAt
                : (DateTimeOffset?)null;
            var latestUndone = latestUndoneByCase.TryGetValue(caseId, out var undoneAt)
                ? undoneAt
                : (DateTimeOffset?)null;

            result.Add(new PrincipalCaseRead(
                CaseReference: header.Reference,
                CaseType: PrincipalCaseReadPolicy.CaseTypeWireName(caseType),
                ClaimNumber: hasFields ? caseFields.ClaimNumber : null,
                VehicleRegistration: hasFields ? caseFields.VehicleRegistration : null,
                CreatedAtUtc: header.CreatedAtUtc,
                LastActivityAtUtc: PrincipalCaseReadPolicy.LastActivityAtUtc(
                    header.CreatedAtUtc,
                    header.StateEnteredAtUtc,
                    latestSendRecorded,
                    latestUndone),
                Closed: PrincipalCaseReadPolicy.ClosedWireName(closureOutcome),
                Reports: reports));
        }

        return result;
    }

    private sealed class CaseKeyRow
    {
        public Guid CaseId { get; init; }

        public DateTimeOffset CreatedAtUtc { get; init; }
    }

    private sealed record CaseHeaderRow(
        Guid CaseId,
        string Reference,
        string Type,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset? StateEnteredAtUtc,
        string? ClosureOutcome);

    private sealed class SnapshotFigureRow
    {
        public Guid GenerationId { get; init; }

        public string? OurReference { get; init; }

        public string? Outcome { get; init; }

        public string? PanelLabour { get; init; }

        public string? PaintLabour { get; init; }

        public string? Materials { get; init; }

        public string? Parts { get; init; }

        public string? Specialist { get; init; }

        public string? Net { get; init; }

        public string? Vat { get; init; }

        public string? Gross { get; init; }

        public string? EngineerValue { get; init; }

        public string? SalvageCategory { get; init; }

        public string? SalvageValue { get; init; }
    }
}
