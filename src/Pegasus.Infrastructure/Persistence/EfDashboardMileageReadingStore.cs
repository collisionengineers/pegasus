using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfDashboardMileageReadingStore(IDbContextFactory<PegasusDbContext> contextFactory) : IDashboardMileageReadingStore
{
    public async Task<DashboardMileageReading> RecordAsync(DashboardMileageReading reading, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentException.ThrowIfNullOrWhiteSpace(reading.OperationKey);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var key = reading.OperationKey;
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [DashboardMileageReadings] WITH (UPDLOCK, HOLDLOCK) WHERE [OperationKey] = {key}", cancellationToken);
        var existing = await context.DashboardMileageReadings.AsNoTracking().SingleOrDefaultAsync(item => item.OperationKey == key, cancellationToken);
        if (existing is not null) return Map(existing);
        var entity = new DashboardMileageReadingEntity
        {
            Id = Guid.NewGuid(), IntakeReceiptId = reading.IntakeReceiptId, IntakeAssetId = reading.IntakeAssetId,
            ContentHash = reading.ContentHash.ToLowerInvariant(), LabelledDashboard = reading.LabelledDashboard,
            Figure = reading.Figure, Unit = reading.Unit.ToString(), Confidence = reading.Confidence,
            DeclineReason = reading.DeclineReason?.ToString(), EngineVersion = reading.EngineVersion, OperationKey = key
        };
        context.DashboardMileageReadings.Add(entity);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    public async Task<DashboardMileageReading?> FindByAssetAsync(Guid intakeAssetId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.DashboardMileageReadings.AsNoTracking().Where(item => item.IntakeAssetId == intakeAssetId)
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : Map(row);
    }

    private static DashboardMileageReading Map(DashboardMileageReadingEntity row) => new(
        row.IntakeReceiptId, row.IntakeAssetId, row.ContentHash, row.LabelledDashboard, row.Figure,
        Enum.Parse<DashboardMileageUnit>(row.Unit), row.Confidence,
        row.DeclineReason is null ? null : Enum.Parse<DashboardDeclineReason>(row.DeclineReason), row.EngineVersion, row.OperationKey);
}
