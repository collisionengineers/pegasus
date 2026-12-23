using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// SQL-backed <see cref="IPrincipalCaseReadStore"/>. Paging selects eligible
/// Case keys first with no JSON, then projects only that page's Cases and
/// their chosen sent generations in bounded set reads. One eligibility
/// predicate (built from <see cref="PrincipalCaseReadPolicy.ExcludedWorkflowStates"/>)
/// and one nullable-aware activity expression serve the key query, detail
/// lookup and final projection alike, and the final statement re-checks
/// eligibility for every Case about to be returned.
/// </summary>
internal sealed class EfPrincipalCaseReadStore(
    IDbContextFactory<PegasusDbContext> contextFactory)
    : IPrincipalCaseReadStore
{
    private static readonly string[] ExcludedWorkflowStates =
        PrincipalCaseReadPolicy.ExcludedWorkflowStates
            .Select(state => state.ToString())
            .ToArray();

    private static readonly string[] CaseFieldNames =
    [
        CaseDataFieldNames.ClaimNumber,
        CaseDataFieldNames.VehicleRegistration
    ];

    private static readonly string ExcludedStateParametersSql = string.Join(
        ", ",
        Enumerable.Range(0, ExcludedWorkflowStates.Length)
            .Select(index => $"@excludedState{index.ToString(CultureInfo.InvariantCulture)}"));

    private static readonly string EligibilityPredicateSql =
        $"[c].[PrincipalId] = @principalId AND [c].[Type] <> @triageType AND [w].[State] NOT IN ({ExcludedStateParametersSql})";

    private const string ActivityAtUtcSql = $"""
        (
            SELECT MAX([a].[AtUtc])
            FROM (
                SELECT [c].[CreatedAtUtc] AS [AtUtc]
                UNION ALL
                SELECT [w].[StateEnteredAtUtc] AS [AtUtc]
                UNION ALL
                SELECT [rs].[RecordedAtUtc] AS [AtUtc]
                FROM ({ReportSends.AllSql}) AS [rs]
                WHERE [rs].[CaseId] = [c].[Id]
                UNION ALL
                SELECT [d].[UndoneAtUtc] AS [AtUtc]
                FROM [CaseDeclaredReportSends] AS [d]
                INNER JOIN [CaseWorks] AS [cw] ON [cw].[Id] = [d].[WorkId]
                INNER JOIN [CaseReportGenerations] AS [dg]
                    ON [dg].[Id] = [d].[GenerationId] AND [dg].[WorkId] = [d].[WorkId]
                WHERE [cw].[CaseId] = [c].[Id]
                    AND [dg].[IsInitial] = CAST(0 AS bit)
                    AND [d].[UndoneAtUtc] IS NOT NULL
            ) AS [a]
            WHERE [a].[AtUtc] IS NOT NULL
        )
        """;

    private static readonly string PageKeysSql = $"""
        SELECT TOP (@take) [c].[Id] AS [CaseId], [c].[CreatedAtUtc]
        FROM [Cases] AS [c]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE {EligibilityPredicateSql}
            AND (
                @afterId IS NULL
                OR [c].[CreatedAtUtc] > @afterCreatedAtUtc
                OR ([c].[CreatedAtUtc] = @afterCreatedAtUtc AND [c].[Id] > @afterId)
            )
        ORDER BY [c].[CreatedAtUtc] ASC, [c].[Id] ASC
        """;

    private static readonly string PageKeysSinceSql = $"""
        SELECT TOP (@take) [c].[Id] AS [CaseId], [c].[CreatedAtUtc]
        FROM [Cases] AS [c]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE {EligibilityPredicateSql}
            AND (
                @afterId IS NULL
                OR [c].[CreatedAtUtc] > @afterCreatedAtUtc
                OR ([c].[CreatedAtUtc] = @afterCreatedAtUtc AND [c].[Id] > @afterId)
            )
            AND {ActivityAtUtcSql} >= @sinceUtc
        ORDER BY [c].[CreatedAtUtc] ASC, [c].[Id] ASC
        """;

    private static readonly string DetailCaseIdSql = $"""
        SELECT TOP (1) [c].[Id] AS [CaseId]
        FROM [Cases] AS [c]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE {EligibilityPredicateSql}
            AND ([c].[Reference] = @reference OR [c].[AuditReference] = @reference)
        """;

    private static readonly string FinalHeadersSql = $"""
        SELECT [c].[Id] AS [CaseId],
            [c].[Reference],
            [c].[Type],
            [c].[CreatedAtUtc],
            [w].[ClosureOutcome],
            {ActivityAtUtcSql} AS [LastActivityAtUtc]
        FROM OPENJSON(@caseIdsJson) WITH ([CaseId] uniqueidentifier '$') AS [page]
        INNER JOIN [Cases] AS [c] ON [c].[Id] = [page].[CaseId]
        INNER JOIN [CaseWorkflows] AS [w] ON [w].[CaseId] = [c].[Id]
        WHERE {EligibilityPredicateSql}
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
        var parameters = CreateEligibilityParameters(principalId);
        parameters.Add(new SqlParameter("@take", SqlDbType.Int) { Value = limit + 1 });
        parameters.Add(new SqlParameter("@afterId", SqlDbType.UniqueIdentifier) { Value = (object?)after?.Id ?? DBNull.Value });
        parameters.Add(new SqlParameter("@afterCreatedAtUtc", SqlDbType.DateTimeOffset) { Value = (object?)after?.SortKey ?? DBNull.Value });
        if (sinceUtc is { } since)
        {
            parameters.Add(new SqlParameter("@sinceUtc", SqlDbType.DateTimeOffset) { Value = since });
        }

        var keys = await db.Database.SqlQueryRaw<CaseKeyRow>(sql, parameters.ToArray())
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

        var parameters = CreateEligibilityParameters(principalId);
        parameters.Add(new SqlParameter("@reference", SqlDbType.NVarChar, PrincipalCaseReadPolicy.MaximumReferenceLength)
        {
            Value = reference
        });

        var matched = await db.Database.SqlQueryRaw<CaseIdRow>(DetailCaseIdSql, parameters.ToArray())
            .ToListAsync(cancellationToken);
        if (matched.Count == 0)
        {
            return null;
        }

        var items = await ReadCasesAsync(db, principalId, [matched[0].CaseId], cancellationToken);
        return items.Count == 0 ? null : items[0];
    }

    private static async Task<List<PrincipalCaseRead>> ReadCasesAsync(
        PegasusDbContext db,
        Guid principalId,
        Guid[] orderedCaseIds,
        CancellationToken cancellationToken)
    {
        var requestedIds = orderedCaseIds.ToHashSet();

        // Primary work holds the Case's accepted claim number and vehicle registration
        // (WorkId == Cases.Id), using the Case list's accepted-value semantics.
        var fieldRows = await db.CaseDataFields.AsNoTracking()
            .Where(field => CaseFieldNames.Contains(field.FieldName)
                && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                && EF.Parameter(requestedIds).Contains(field.WorkId))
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

        var workKinds = await db.ActiveCaseWorks.AsNoTracking()
            .Where(work => EF.Parameter(requestedIds).Contains(work.CaseId))
            .Select(work => new { work.Id, work.Kind })
            .ToDictionaryAsync(work => work.Id, work => CaseWorkKinds.Parse(work.Kind), cancellationToken);

        var sends = await ReportSends.All(db)
            .Where(send => EF.Parameter(requestedIds).Contains(send.CaseId))
            .ToListAsync(cancellationToken);

        // One report per work that has a counted send: latest by ReportSendPolicy's
        // (SentAtUtc, SendId) order in C#, ordered primary work first on each Case.
        // A work created between the CaseWorks and ReportSends reads has no kind
        // row here and is skipped rather than faulting the page.
        var latestSendsByCase = ReportSendPolicy
            .Latest(
                sends.Where(send => workKinds.ContainsKey(send.WorkId)),
                send => send.WorkId,
                send => send.SentAtUtc,
                send => send.SendId)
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

        // Most snapshots are valid objects. Read their figures from the
        // covering index; a malformed or scalar JSON snapshot is opened using
        // the former projection so its existing failure behaviour is retained.
        var figureRows = chosenGenerationIds.Count == 0
            ? []
            : await db.Set<CaseReportGenerationFiguresEntity>().AsNoTracking()
                .Where(generation => EF.Parameter(chosenGenerationIds).Contains(generation.Id))
                .Select(generation => new SnapshotFigureRow
                {
                    GenerationId = generation.Id,
                    IsJson = generation.FrozenIsJson,
                    OurReference = generation.FrozenOurReference,
                    Outcome = generation.FrozenOutcome,
                    PanelLabour = generation.FrozenPanelLabour,
                    PaintLabour = generation.FrozenPaintLabour,
                    Materials = generation.FrozenMaterials,
                    Parts = generation.FrozenParts,
                    Specialist = generation.FrozenSpecialist,
                    Net = generation.FrozenNet,
                    Vat = generation.FrozenVat,
                    Gross = generation.FrozenGross,
                    EngineerValue = generation.FrozenEngineerValue,
                    SalvageCategory = generation.FrozenSalvageCategory,
                    SalvageValue = generation.FrozenSalvageValue
                })
                .ToListAsync(cancellationToken);
        var unreadIds = figureRows.Where(row => row.IsJson != 1).Select(row => row.GenerationId).ToHashSet();
        if (unreadIds.Count > 0)
        {
            var fallback = await FrozenReportSnapshot.ReadAsync(
                db.Set<CaseReportGenerationEntity>().AsNoTracking()
                    .Where(generation => EF.Parameter(unreadIds).Contains(generation.Id))
                    .Select(generation => new SnapshotFigureRow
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
                    }), cancellationToken);
            figureRows.RemoveAll(row => row.IsJson != 1);
            figureRows.AddRange(fallback);
        }
        var figuresByGeneration = figureRows.ToDictionary(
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

        // Final statement: re-check eligibility for every Case about to be returned
        // (sent report or not) and compute LastActivityAtUtc with the same SQL
        // expression used by the since filter. Any Case that stopped being eligible
        // mid-read is absent here and dropped.
        var headerParameters = CreateEligibilityParameters(principalId);
        headerParameters.Add(new SqlParameter("@caseIdsJson", SqlDbType.NVarChar, -1)
        {
            Value = JsonSerializer.Serialize(orderedCaseIds)
        });
        var headers = await db.Database.SqlQueryRaw<CaseHeaderRow>(FinalHeadersSql, headerParameters.ToArray())
            .ToListAsync(cancellationToken);
        if (headers.Count == 0)
        {
            return [];
        }

        var headerById = headers.ToDictionary(row => row.CaseId);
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
            if (latestSendsByCase.TryGetValue(caseId, out var caseSends))
            {
                foreach (var send in caseSends)
                {
                    if (!workKinds.TryGetValue(send.WorkId, out var workKind)
                        || !figuresByGeneration.TryGetValue(send.GenerationId, out var snapshot))
                    {
                        continue;
                    }

                    reports.Add(PrincipalCaseReadPolicy.MapReport(
                        caseType,
                        workKind,
                        send.SentAtUtc,
                        snapshot));
                }
            }

            var hasFields = fieldsByCase.TryGetValue(caseId, out var caseFields);
            result.Add(new PrincipalCaseRead(
                CaseReference: header.Reference,
                CaseType: PrincipalCaseReadPolicy.CaseTypeWireName(caseType),
                ClaimNumber: hasFields ? caseFields.ClaimNumber : null,
                VehicleRegistration: hasFields ? caseFields.VehicleRegistration : null,
                CreatedAtUtc: header.CreatedAtUtc,
                LastActivityAtUtc: header.LastActivityAtUtc,
                Closed: PrincipalCaseReadPolicy.ClosedWireName(closureOutcome),
                Reports: reports));
        }

        return result;
    }

    private static List<object> CreateEligibilityParameters(Guid principalId)
    {
        var parameters = new List<object>(ExcludedWorkflowStates.Length + 2)
        {
            new SqlParameter("@principalId", SqlDbType.UniqueIdentifier) { Value = principalId },
            new SqlParameter("@triageType", SqlDbType.NVarChar, 40) { Value = CaseTypeCodes.Triage }
        };
        for (var index = 0; index < ExcludedWorkflowStates.Length; index++)
        {
            parameters.Add(new SqlParameter(
                $"@excludedState{index.ToString(CultureInfo.InvariantCulture)}",
                SqlDbType.NVarChar,
                40)
            {
                Value = ExcludedWorkflowStates[index]
            });
        }

        return parameters;
    }

    private sealed class CaseIdRow
    {
        public Guid CaseId { get; init; }
    }

    private sealed class CaseKeyRow
    {
        public Guid CaseId { get; init; }

        public DateTimeOffset CreatedAtUtc { get; init; }
    }

    private sealed class CaseHeaderRow
    {
        public Guid CaseId { get; init; }

        public string Reference { get; init; } = string.Empty;

        public string Type { get; init; } = string.Empty;

        public DateTimeOffset CreatedAtUtc { get; init; }

        public string? ClosureOutcome { get; init; }

        public DateTimeOffset LastActivityAtUtc { get; init; }
    }

    private sealed class SnapshotFigureRow
    {
        public Guid GenerationId { get; init; }

        public int IsJson { get; init; }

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
