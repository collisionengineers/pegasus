using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One record's Work Centre dismissal: its rows that began at or
/// before <see cref="DismissedAtUtc"/> are hidden for everyone. The record is a
/// Case, an Unidentified item or an AI job, so there is no foreign key.
/// </summary>
internal sealed class WorkCentreDismissalEntity
{
    public Guid RecordId { get; set; }
    public DateTimeOffset DismissedAtUtc { get; set; }
    public required string DismissedBySubjectId { get; set; }
}

internal static class WorkCentreDismissalModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<WorkCentreDismissalEntity>(entity =>
        {
            entity.ToTable("WorkCentreDismissals");
            entity.HasKey(item => item.RecordId);
            entity.Property(item => item.RecordId).ValueGeneratedNever();
            entity.Property(item => item.DismissedBySubjectId).HasMaxLength(200).IsRequired();
        });
    }
}

internal sealed class EfWorkCentreDismissalStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWorkCentreDismissalStore
{
    public async Task DismissAsync(
        Guid recordId,
        DateTimeOffset dismissedAtUtc,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Two dismissals of one record queue on an exclusive per-record
        // application lock, so the second always finds the first's committed
        // row: no insert can collide, no primary-key violation is raised, and
        // so none is logged as an error. The lock is on the record, not on a
        // key range: different records take different lock resources, and
        // the range locks a serializable MERGE takes on missing keys are not
        // used. Read committed, as the other stores that take an
        // application lock.
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var lockResource = $"work-centre-dismissal:{recordId:N}";
        // A first dismissal inserts; a strictly later one moves the instant
        // and the actor on; an equal or earlier one finds the row and
        // changes nothing.
        await context.Database.ExecuteSqlAsync(
            $"""
             DECLARE @lockResult int;
             EXEC @lockResult = sp_getapplock
                 @Resource = {lockResource},
                 @LockMode = 'Exclusive',
                 @LockOwner = 'Transaction',
                 @LockTimeout = 15000;
             IF @lockResult < 0 THROW 51205, 'The Work Centre dismissal lock was not granted.', 1;
             UPDATE [WorkCentreDismissals]
                SET [DismissedAtUtc] = {dismissedAtUtc},
                    [DismissedBySubjectId] = {actor.SubjectId}
              WHERE [RecordId] = {recordId} AND [DismissedAtUtc] < {dismissedAtUtc};
             IF NOT EXISTS (SELECT 1 FROM [WorkCentreDismissals] WHERE [RecordId] = {recordId})
                 INSERT INTO [WorkCentreDismissals] ([RecordId], [DismissedAtUtc], [DismissedBySubjectId])
                 VALUES ({recordId}, {dismissedAtUtc}, {actor.SubjectId});
             """,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, DateTimeOffset>> ListAsync(
        IReadOnlyCollection<Guid> recordIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recordIds);
        if (recordIds.Count == 0)
        {
            return new Dictionary<Guid, DateTimeOffset>();
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // One JSON parameter however many records the list holds.
        var ids = recordIds.ToArray();
        return await context.Set<WorkCentreDismissalEntity>().AsNoTracking()
            .Where(item => EF.Parameter(ids).Contains(item.RecordId))
            .ToDictionaryAsync(item => item.RecordId, item => item.DismissedAtUtc, cancellationToken);
    }
}
