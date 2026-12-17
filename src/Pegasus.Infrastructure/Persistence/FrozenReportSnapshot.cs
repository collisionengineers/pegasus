using System.Globalization;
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
    /// generation's <see cref="CaseReportGenerationEntity.FrozenAgreedFee"/>:
    /// the same JSON_VALUE, and null for a snapshot that is not a JSON object.
    /// </summary>
    public const string AgreedFeeColumnSql =
        "CASE WHEN ISJSON([SnapshotJson]) = 1 THEN JSON_VALUE([SnapshotJson], N'" + AgreedFeePath + "') END";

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
        if (generationIds.Count == 0)
        {
            return [];
        }

        var ids = generationIds.ToHashSet();
        var rows = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(generation => EF.Parameter(ids).Contains(generation.Id))
            .Select(generation => new FeeRow
            {
                GenerationId = generation.Id,
                AgreedFee = generation.FrozenAgreedFee,
            })
            .ToListAsync(cancellationToken);
        var unread = rows.Where(row => row.AgreedFee is null).Select(row => row.GenerationId).ToHashSet();
        if (unread.Count > 0)
        {
            rows = [
                .. rows.Where(row => row.AgreedFee is not null),
                .. await ReadAsync(
                    db.Set<CaseReportGenerationEntity>().AsNoTracking()
                        .Where(generation => EF.Parameter(unread).Contains(generation.Id))
                        .Select(generation => new FeeRow
                        {
                            GenerationId = generation.Id,
                            AgreedFee = SqlJson.Value(generation.SnapshotJson, AgreedFeePath),
                        }),
                    cancellationToken),
            ];
        }
        return rows.ToDictionary(row => row.GenerationId, row => AgreedFee(row.GenerationId, row.AgreedFee));
    }

    private sealed class FeeRow
    {
        public Guid GenerationId { get; init; }

        public string? AgreedFee { get; init; }
    }
}
