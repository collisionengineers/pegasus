using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One state row per configured WhatsApp reader, keyed by its stable reader id.
/// A heartbeat or a batch updates only its own reader's row atomically so an
/// older batch completing after a newer heartbeat preserves the newer report
/// while still advancing the reader's latest accepted batch time.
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
        var failureCode = WhatsAppBridgeHealthPolicy.FailureCode(report);
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            // One atomic row-locked UPDATE preserves newer heartbeat reports when
            // an older batch completes later, while still advancing the reader's
            // latest accepted batch timestamp monotonically.
            var updated = await context.Set<WhatsAppBridgeStateEntity>()
                .Where(item => item.Id == id)
                .ExecuteUpdateAsync(setters =>
                {
                    setters.SetProperty(
                        item => item.HostMachineName,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.HostMachineName
                            : item.HostMachineName);
                    setters.SetProperty(
                        item => item.LastHeartbeatUtc,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? (DateTimeOffset?)nowUtc
                            : item.LastHeartbeatUtc);
                    if (batchAccepted)
                    {
                        setters.SetProperty(
                            item => item.LastSuccessfulBatchUtc,
                            item => item.LastSuccessfulBatchUtc == null || item.LastSuccessfulBatchUtc < nowUtc
                                ? (DateTimeOffset?)nowUtc
                                : item.LastSuccessfulBatchUtc);
                    }

                    setters.SetProperty(
                        item => item.LastWalWriteUtc,
                        item => report.LastWalWriteUtc != null
                            && (item.LastWalWriteUtc == null || item.LastWalWriteUtc < report.LastWalWriteUtc)
                            ? report.LastWalWriteUtc
                            : item.LastWalWriteUtc);
                    setters.SetProperty(
                        item => item.WhatsAppProcessRunning,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.WhatsAppProcessRunning
                            : item.WhatsAppProcessRunning);
                    setters.SetProperty(
                        item => item.ManifestFileNumber,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.ManifestFileNumber
                            : item.ManifestFileNumber);
                    setters.SetProperty(
                        item => item.LoadedKeyCount,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.LoadedKeyCount
                            : item.LoadedKeyCount);
                    setters.SetProperty(
                        item => item.DecryptionFailureCount,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.DecryptionFailureCount
                            : item.DecryptionFailureCount);
                    setters.SetProperty(
                        item => item.ProtobufFailureCount,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.ProtobufFailureCount
                            : item.ProtobufFailureCount);
                    setters.SetProperty(
                        item => item.UndecodedRecordCount,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.UndecodedRecordCount
                            : item.UndecodedRecordCount);
                    setters.SetProperty(
                        item => item.UnresolvedKeyIdsJson,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.UnresolvedKeyIdsJson
                            : item.UnresolvedKeyIdsJson);
                    setters.SetProperty(
                        item => item.StoreResetDetected,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.StoreResetDetected
                            : item.StoreResetDetected);
                    setters.SetProperty(
                        item => item.DiskFreeBytes,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? report.DiskFreeBytes
                            : item.DiskFreeBytes);
                    setters.SetProperty(
                        item => item.LastFailureCode,
                        item => item.LastHeartbeatUtc == null || item.LastHeartbeatUtc <= nowUtc
                            ? failureCode
                            : item.LastFailureCode);
                }, cancellationToken);
            if (updated > 0)
            {
                return;
            }

            context.Set<WhatsAppBridgeStateEntity>().Add(new WhatsAppBridgeStateEntity
            {
                Id = id,
                HostMachineName = report.HostMachineName,
                LastHeartbeatUtc = nowUtc,
                LastSuccessfulBatchUtc = batchAccepted ? nowUtc : null,
                LastWalWriteUtc = report.LastWalWriteUtc,
                WhatsAppProcessRunning = report.WhatsAppProcessRunning,
                ManifestFileNumber = report.ManifestFileNumber,
                LoadedKeyCount = report.LoadedKeyCount,
                DecryptionFailureCount = report.DecryptionFailureCount,
                ProtobufFailureCount = report.ProtobufFailureCount,
                UndecodedRecordCount = report.UndecodedRecordCount,
                UnresolvedKeyIdsJson = report.UnresolvedKeyIdsJson,
                StoreResetDetected = report.StoreResetDetected,
                DiskFreeBytes = report.DiskFreeBytes,
                LastFailureCode = failureCode
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateException exception)
                when (attempt < 2 && exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
            {
                // Another report created the row concurrently; apply the atomic update.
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
        entity.LastFailureCode) { LastStoreChangeUtc = entity.LastStoreChangeUtc };
}
