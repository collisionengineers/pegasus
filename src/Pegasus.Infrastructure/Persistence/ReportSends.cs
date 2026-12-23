using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The report sends <see cref="ReportSendPolicy"/> counts: one row for
/// each report an observed Pegasus report e-mail carried, its generation
/// named by <c>ContextId</c> and, when the e-mail carried both works'
/// reports, by <c>SecondContextId</c> too. The Work Centre and every
/// Management Report read report sends here and nowhere else. A send of an
/// initial report is not a report send: it is counted nowhere.
/// </summary>
internal static class ReportSends
{
    /// <summary>
    /// The single SQL definition of every counted report send: observed
    /// Pegasus report e-mails and standing declared marks, never initial
    /// reports. <see cref="All"/> composes it directly, and SQL callers that
    /// filter on counted sends embed it rather than keeping a second copy of
    /// its predicates.
    /// </summary>
    internal const string AllSql = """
        SELECT [s].[Id] AS [SendId], [c].[CaseId], [c].[WorkId], [c].[Id] AS [GenerationId],
            COALESCE([s].[ProviderSentAtUtc], [s].[ObservedSentAtUtc]) AS [SentAtUtc],
            [s].[ObservedSentAtUtc] AS [RecordedAtUtc],
            CAST([s].[ActorKind] AS nvarchar(40)) AS [ActorKind],
            CAST([s].[ActorSubjectId] AS nvarchar(200)) AS [ActorSubjectId]
        FROM [StaffMailSendOperations] AS [s]
        INNER JOIN [CaseReportGenerations] AS [c] ON [c].[Id] = [s].[ContextId]
        WHERE [c].[IsInitial] = CAST(0 AS bit)
            AND [s].[Purpose] = N'CaseReport'
            AND [s].[State] = N'Sent'
            AND [s].[ObservedSentAtUtc] IS NOT NULL
        UNION ALL
        SELECT [s].[Id] AS [SendId], [c].[CaseId], [c].[WorkId], [c].[Id] AS [GenerationId],
            COALESCE([s].[ProviderSentAtUtc], [s].[ObservedSentAtUtc]) AS [SentAtUtc],
            [s].[ObservedSentAtUtc] AS [RecordedAtUtc],
            CAST([s].[ActorKind] AS nvarchar(40)) AS [ActorKind],
            CAST([s].[ActorSubjectId] AS nvarchar(200)) AS [ActorSubjectId]
        FROM [StaffMailSendOperations] AS [s]
        INNER JOIN [CaseReportGenerations] AS [c] ON [c].[Id] = [s].[SecondContextId]
        WHERE [c].[IsInitial] = CAST(0 AS bit)
            AND [s].[Purpose] = N'CaseReport'
            AND [s].[State] = N'Sent'
            AND [s].[ObservedSentAtUtc] IS NOT NULL
        UNION ALL
        SELECT [d].[Id] AS [SendId], [dg].[CaseId], [dg].[WorkId], [dg].[Id] AS [GenerationId],
            [d].[MarkedAtUtc] AS [SentAtUtc],
            [d].[MarkedAtUtc] AS [RecordedAtUtc],
            CAST(N'Staff' AS nvarchar(40)) AS [ActorKind],
            LOWER(CONVERT(nvarchar(200), [d].[CreditedEngineerId])) AS [ActorSubjectId]
        FROM [CaseDeclaredReportSends] AS [d]
        INNER JOIN [CaseReportGenerations] AS [dg]
            ON [dg].[Id] = [d].[GenerationId] AND [dg].[WorkId] = [d].[WorkId]
        WHERE [d].[UndoneAtUtc] IS NULL AND [dg].[IsInitial] = CAST(0 AS bit)
        """;

    /// <summary>Every observed send of every report, as a query a reader composes.</summary>
    public static IQueryable<ReportSendRow> All(PegasusDbContext db) =>
        db.Database.SqlQueryRaw<ReportSendRow>(AllSql);

    /// <summary>
    /// Every send in the half-open period <c>[from, to)</c>, each marked first
    /// or not over its report's every send before it, whoever made them, with
    /// the Case and work facts the Management Reports split and time by. One
    /// statement reads the sends of the reports sent in the period, up to its
    /// end.
    /// </summary>
    public static async Task<IReadOnlyList<ReportSendFact>> InPeriodAsync(
        PegasusDbContext db,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        CancellationToken cancellationToken)
    {
        // Keep the window's send eligibility aligned with All.
        var rows = await db.Database.SqlQuery<ReportSendWindowRow>($"""
            SELECT [h].[SendId],
                [h].[CaseId],
                [h].[WorkId],
                [h].[GenerationId],
                [h].[SentAtUtc],
                [h].[ActorKind],
                [h].[ActorSubjectId],
                [c1].[PrincipalId],
                [p].[Code] AS [PrincipalCode],
                [c1].[Type] AS [CaseType],
                [c0].[Kind] AS [WorkKind],
                [c0].[CreatedAtUtc] AS [WorkCreatedAtUtc],
                (SELECT TOP(1) [i].[ReceivedAtUtc]
                 FROM [IntakeReceipts] AS [i]
                 WHERE [i].[Id] = [c1].[OriginIntakeReceiptId]) AS [ReceivedAtUtc]
            FROM (
                SELECT [sends].*,
                    MAX([sends].[SentAtUtc]) OVER (PARTITION BY [sends].[WorkId]) AS [LastSendBeforeEnd]
                FROM (
                    SELECT [s].[Id] AS [SendId],
                        [c].[CaseId],
                        [c].[WorkId],
                        [c].[Id] AS [GenerationId],
                        COALESCE([s].[ProviderSentAtUtc], [s].[ObservedSentAtUtc]) AS [SentAtUtc],
                        [s].[ActorKind],
                        [s].[ActorSubjectId]
                    FROM [StaffMailSendOperations] AS [s]
                    CROSS JOIN [CaseReportGenerations] AS [c]
                    WHERE ([c].[Id] = [s].[ContextId] OR [c].[Id] = [s].[SecondContextId])
                        AND [c].[IsInitial] = CAST(0 AS bit)
                        AND [s].[Purpose] = N'CaseReport'
                        AND [s].[State] = N'Sent'
                        AND [s].[ObservedSentAtUtc] IS NOT NULL
                        AND COALESCE([s].[ProviderSentAtUtc], [s].[ObservedSentAtUtc]) < {toUtc}
                    UNION ALL
                    SELECT [d].[Id] AS [SendId], [dg].[CaseId], [dg].[WorkId], [dg].[Id] AS [GenerationId],
                        [d].[MarkedAtUtc] AS [SentAtUtc], N'Staff' AS [ActorKind],
                        LOWER(CONVERT(nvarchar(36), [d].[CreditedEngineerId])) AS [ActorSubjectId]
                    FROM [CaseDeclaredReportSends] AS [d]
                    INNER JOIN [CaseReportGenerations] AS [dg]
                        ON [dg].[Id] = [d].[GenerationId] AND [dg].[WorkId] = [d].[WorkId]
                    WHERE [d].[UndoneAtUtc] IS NULL AND [dg].[IsInitial] = CAST(0 AS bit)
                        AND [d].[MarkedAtUtc] < {toUtc}
                ) AS [sends]
            ) AS [h]
            INNER JOIN [CaseWorks] AS [c0] ON [h].[WorkId] = [c0].[Id] AND [c0].[UndoneAtUtc] IS NULL
            INNER JOIN [Cases] AS [c1] ON [h].[CaseId] = [c1].[Id]
            INNER JOIN [Principals] AS [p] ON [c1].[PrincipalId] = [p].[Id]
            WHERE [h].[LastSendBeforeEnd] >= {fromUtc}
            """).ToListAsync(cancellationToken);

        var facts = rows.Select(row => new ReportSendFact
        {
            SendId = row.SendId,
            CaseId = row.CaseId,
            WorkId = row.WorkId,
            GenerationId = row.GenerationId,
            SentAtUtc = row.SentAtUtc,
            ActorKind = Enum.Parse<ActorKind>(row.ActorKind, ignoreCase: true),
            ActorSubjectId = row.ActorSubjectId,
            PrincipalId = row.PrincipalId,
            PrincipalCode = row.PrincipalCode,
            CaseType = row.CaseType,
            WorkKind = row.WorkKind,
            WorkCreatedAtUtc = row.WorkCreatedAtUtc,
            ReceivedAtUtc = row.ReceivedAtUtc
        }).ToList();

        foreach (var (send, isFirst) in ReportSendPolicy.Classify(
            facts, row => row.WorkId, row => row.SentAtUtc, row => row.SendId))
        {
            send.IsFirst = isFirst;
        }

        return [.. facts.Where(row => row.SentAtUtc >= fromUtc)];
    }
}

/// <summary>Raw SQL columns used by the windowed report-send period read.</summary>
internal sealed record ReportSendWindowRow(
    Guid SendId,
    Guid CaseId,
    Guid WorkId,
    Guid GenerationId,
    DateTimeOffset SentAtUtc,
    string ActorKind,
    string ActorSubjectId,
    Guid PrincipalId,
    string PrincipalCode,
    string CaseType,
    string WorkKind,
    DateTimeOffset WorkCreatedAtUtc,
    DateTimeOffset? ReceivedAtUtc);

/// <summary>One report one observed e-mail carried.</summary>
internal sealed class ReportSendRow
{
    public Guid SendId { get; init; }

    public Guid CaseId { get; init; }

    public Guid WorkId { get; init; }

    public Guid GenerationId { get; init; }

    public DateTimeOffset SentAtUtc { get; init; }

    public DateTimeOffset RecordedAtUtc { get; init; }

    public string ActorKind { get; init; } = string.Empty;

    public string ActorSubjectId { get; init; } = string.Empty;
}

/// <summary>A send in a period with its report's Case and work facts, and whether it is the report's first send.</summary>
internal sealed class ReportSendFact
{
    public Guid SendId { get; init; }

    public Guid CaseId { get; init; }

    public Guid WorkId { get; init; }

    public Guid GenerationId { get; init; }

    public DateTimeOffset SentAtUtc { get; init; }

    public ActorKind ActorKind { get; init; }

    public string ActorSubjectId { get; init; } = string.Empty;

    public Guid PrincipalId { get; init; }

    public string PrincipalCode { get; init; } = string.Empty;

    public string CaseType { get; init; } = string.Empty;

    public string WorkKind { get; init; } = string.Empty;

    public DateTimeOffset WorkCreatedAtUtc { get; init; }

    public DateTimeOffset? ReceivedAtUtc { get; init; }

    /// <summary>Whether this is the report's first send; every other send of it is a re-send.</summary>
    public bool IsFirst { get; set; }

    /// <summary>The split: an Audit report (<see cref="CaseWorkKinds.IsAuditReport"/>) or an Inspection report.</summary>
    public bool IsAudit => CaseWorkKinds.IsAuditReport(CaseType, WorkKind);

    /// <summary>When the turnaround to this send starts (<see cref="ReportSendPolicy.TurnaroundStart"/>).</summary>
    public DateTimeOffset? TurnaroundStartUtc =>
        ReportSendPolicy.TurnaroundStart(CaseWorkKinds.Parse(WorkKind), ReceivedAtUtc, WorkCreatedAtUtc);
}
