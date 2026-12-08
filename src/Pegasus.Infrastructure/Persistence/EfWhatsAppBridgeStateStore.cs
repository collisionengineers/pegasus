using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One state row per configured WhatsApp reader, keyed by its stable reader id.
/// A heartbeat or a batch updates only its own reader's row; two reports for
/// the same reader racing to create it settle on the second one's values.
/// </summary>
internal sealed class EfWhatsAppBridgeStateStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppBridgeStates
{
    public async Task<IReadOnlyList<WhatsAppBridgeState>> ListAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.Set<WhatsAppBridgeStateEntity>()
            .AsNoTracking()
            .OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        return [.. entities.Select(Map)];
    }

    public async Task<WhatsAppBridgeState?> GetAsync(string readerId, CancellationToken cancellationToken)
    {
        var id = WhatsAppReaderIds.Normalize(readerId);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<WhatsAppBridgeStateEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task RecordAsync(
        string readerId,
        WhatsAppBridgeHealthReport report,
        bool batchAccepted,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var id = WhatsAppReaderIds.Normalize(readerId);
        ArgumentNullException.ThrowIfNull(report);
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await context.Set<WhatsAppBridgeStateEntity>()
                .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
            if (entity is null)
            {
                entity = new WhatsAppBridgeStateEntity { Id = id };
                context.Set<WhatsAppBridgeStateEntity>().Add(entity);
            }

            entity.HostMachineName = report.HostMachineName;
            entity.LastHeartbeatUtc = nowUtc;
            if (batchAccepted)
            {
                entity.LastSuccessfulBatchUtc = nowUtc;
            }

            entity.LastWalWriteUtc = report.LastWalWriteUtc;
            entity.WhatsAppProcessRunning = report.WhatsAppProcessRunning;
            entity.ManifestFileNumber = report.ManifestFileNumber;
            entity.LoadedKeyCount = report.LoadedKeyCount;
            entity.DecryptionFailureCount = report.DecryptionFailureCount;
            entity.ProtobufFailureCount = report.ProtobufFailureCount;
            entity.UndecodedRecordCount = report.UndecodedRecordCount;
            entity.UnresolvedKeyIdsJson = report.UnresolvedKeyIdsJson;
            entity.StoreResetDetected = report.StoreResetDetected;
            entity.DiskFreeBytes = report.DiskFreeBytes;
            entity.LastFailureCode = WhatsAppBridgeHealthPolicy.FailureCode(report);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException exception)
                when (attempt == 0 && exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
            {
                // The other report created the row first; update it instead.
            }
        }
    }

    internal static WhatsAppBridgeState Map(WhatsAppBridgeStateEntity entity) => new(
        entity.Id,
        new WhatsAppBridgeHealthReport(
            entity.HostMachineName,
            entity.WhatsAppProcessRunning,
            entity.ManifestFileNumber,
            entity.LoadedKeyCount,
            entity.DecryptionFailureCount,
            entity.ProtobufFailureCount,
            entity.UndecodedRecordCount,
            entity.UnresolvedKeyIdsJson,
            entity.StoreResetDetected,
            entity.LastWalWriteUtc,
            entity.DiskFreeBytes),
        entity.LastHeartbeatUtc,
        entity.LastSuccessfulBatchUtc,
        entity.LastFailureCode);
}
