using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The reader's one state row. A heartbeat or a batch overwrites it; two
/// reports racing to create it settle on the second one's values.
/// </summary>
internal sealed class EfWhatsAppBridgeStateStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppBridgeStates
{
    public async Task<WhatsAppBridgeState?> GetAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<WhatsAppBridgeStateEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == WhatsAppBridgeStateEntity.SingletonId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task RecordAsync(
        WhatsAppBridgeHealthReport report,
        bool batchAccepted,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var entity = await context.Set<WhatsAppBridgeStateEntity>()
                .SingleOrDefaultAsync(item => item.Id == WhatsAppBridgeStateEntity.SingletonId, cancellationToken);
            if (entity is null)
            {
                entity = new WhatsAppBridgeStateEntity { Id = WhatsAppBridgeStateEntity.SingletonId };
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
