using System.Globalization;
using System.Linq.Expressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one reading of a frozen report snapshot's figures. A figure is read in
/// the database as text (<see cref="SqlJson.Value"/>) and made a number here, so
/// a snapshot without a valid figure stops the read; it is never a zero.
/// </summary>
internal static class FrozenReportSnapshot
{
    /// <summary>SQL Server's error for JSON text that is not well formed.</summary>
    private const int JsonNotWellFormed = 13609;

    /// <summary>Where the snapshot freezes the agreed fee.</summary>
    public const string AgreedFeePath = "$.agreedFee";

    /// <summary>Frozen report identity, outcome, printed repair-cost and total-loss paths.</summary>
    public const string OurReferencePath = "$.report.ourReference";
    public const string OutcomePath = "$.report.outcome";
    public const string PrintedPanelLabourPath = "$.report.costs.totals.printed.panelLabour";
    public const string PrintedPaintLabourPath = "$.report.costs.totals.printed.paintLabour";
    public const string PrintedMaterialsPath = "$.report.costs.totals.printed.materials";
    public const string PrintedPartsPath = "$.report.costs.totals.printed.parts";
    public const string PrintedSpecialistPath = "$.report.costs.totals.printed.specialist";
    public const string PrintedNetPath = "$.report.costs.totals.printed.net";
    public const string PrintedVatPath = "$.report.costs.totals.printed.vat";
    public const string PrintedGrossPath = "$.report.costs.totals.printed.gross";
    public const string EngineerValuePath = "$.report.engineerValue";
    public const string SalvageCategoryPath = "$.report.salvageCategory";
    public const string SalvageValuePath = "$.report.salvageValue";

    /// <summary>
    /// The database's reading of <see cref="AgreedFeePath"/> as the
    /// generation's <see cref="CaseReportGenerationFiguresEntity.FrozenAgreedFee"/>:
    /// the same JSON_VALUE, and null for a snapshot that is not a JSON object.
    /// </summary>
    public const string AgreedFeeColumnSql =
        "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'" + AgreedFeePath + "') END";

    /// <summary>
    /// The database's reading of <see cref="OutcomePath"/> as the
    /// generation's <see cref="CaseReportGenerationFiguresEntity.FrozenOutcome"/>,
    /// on the same terms as <see cref="AgreedFeeColumnSql"/>.
    /// </summary>
    public const string OutcomeColumnSql =
        "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'" + OutcomePath + "') END";

    /// <summary>The index on the generation's Id that carries its frozen outcome.</summary>
    public const string OutcomeIndex = "IX_CaseReportGenerations_Id_FrozenOutcome";

    public static string ColumnSql(string path) =>
        "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'" + path + "') END";

    public static decimal? Number(string? value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    public static decimal AgreedFee(Guid generationId, string? value) =>
        Number(value)
            ?? throw new InvalidDataException(
                $"The frozen snapshot of report generation '{generationId}' has no valid agreed fee.");

    /// <summary>
    /// Runs a read that takes figures from snapshots. SQL Server raises when a
    /// snapshot is not JSON at all; that leaves as the read's own failure.
    /// </summary>
    public static async Task<List<T>> ReadAsync<T>(IQueryable<T> query, CancellationToken cancellationToken)
    {
        try
        {
            return await query.ToListAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number == JsonNotWellFormed)
        {
            throw new InvalidDataException("A frozen report snapshot is unreadable.", exception);
        }
    }

    /// <summary>
    /// The agreed fee frozen in each named generation: a report's fee is the
    /// one frozen in the report its first send carried. One statement reads
    /// the generations' frozen fees, passed as one parameter, from the index
    /// that carries them; only a generation with none there has its snapshot
    /// opened, so a missing fee or a snapshot that is not JSON fails as it
    /// always has (#2674).
    /// </summary>
    public static async Task<Dictionary<Guid, decimal>> ReadAgreedFeesAsync(
        PegasusDbContext db,
        IReadOnlyCollection<Guid> generationIds,
        CancellationToken cancellationToken)
    {
        var rows = await ReadFrozenAsync(
            db,
            generationIds,
            generation => new FrozenValue { GenerationId = generation.Id, Value = generation.FrozenAgreedFee },
            generation => new FrozenValue
            {
                GenerationId = generation.Id,
                Value = SqlJson.Value(generation.SnapshotJson, AgreedFeePath),
            },
            cancellationToken);
        return rows.ToDictionary(row => row.GenerationId, row => AgreedFee(row.GenerationId, row.Value));
    }

    /// <summary>
    /// The outcome frozen in each named generation, as the snapshot wrote it,
    /// read the way <see cref="ReadAgreedFeesAsync"/> reads the fee: from the
    /// index that carries it, opening only the snapshot of a generation with
    /// none there. Before this the Outcomes report opened every snapshot of
    /// its period (about 145 KB each) and its statement ran to the 30 second
    /// limit on production (#2855). A generation with no outcome comes back
    /// with null, for the caller to refuse.
    /// </summary>
    public static async Task<Dictionary<Guid, string?>> ReadOutcomesAsync(
        PegasusDbContext db,
        IReadOnlyCollection<Guid> generationIds,
        CancellationToken cancellationToken)
    {
        var rows = await ReadFrozenAsync(
            db,
            generationIds,
            generation => new FrozenValue { GenerationId = generation.Id, Value = generation.FrozenOutcome },
            generation => new FrozenValue
            {
                GenerationId = generation.Id,
                Value = SqlJson.Value(generation.SnapshotJson, OutcomePath),
            },
            cancellationToken);
        return rows.ToDictionary(row => row.GenerationId, row => row.Value);
    }

    /// <summary>
    /// One statement reads the named generations' value from the index that
    /// carries it; a second opens the snapshots of only those with none
    /// there, so a missing value or a snapshot that is not JSON fails as it
    /// always has.
    /// </summary>
    private static async Task<List<FrozenValue>> ReadFrozenAsync(
        PegasusDbContext db,
        IReadOnlyCollection<Guid> generationIds,
        Expression<Func<CaseReportGenerationFiguresEntity, FrozenValue>> fromIndex,
        Expression<Func<CaseReportGenerationEntity, FrozenValue>> fromSnapshot,
        CancellationToken cancellationToken)
    {
        if (generationIds.Count == 0)
        {
            return [];
        }

        var ids = generationIds.ToHashSet();
        var rows = await db.Set<CaseReportGenerationFiguresEntity>().AsNoTracking()
            .Where(generation => EF.Parameter(ids).Contains(generation.Id))
            .Select(fromIndex)
            .ToListAsync(cancellationToken);
        var unread = rows.Where(row => row.Value is null).Select(row => row.GenerationId).ToHashSet();
        if (unread.Count == 0)
        {
            return rows;
        }

        return [
            .. rows.Where(row => row.Value is not null),
            .. await ReadAsync(
                db.Set<CaseReportGenerationEntity>().AsNoTracking()
                    .Where(generation => EF.Parameter(unread).Contains(generation.Id))
                    .Select(fromSnapshot),
                cancellationToken),
        ];
    }

    private sealed class FrozenValue
    {
        public Guid GenerationId { get; init; }

        public string? Value { get; init; }
    }
}
