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
        // One atomic statement: a first dismissal inserts, a later one moves
        // the instant and the actor on, and an equal or earlier one finds the
        // row and changes nothing. HOLDLOCK keeps two first dismissals of one
        // record from both choosing the insert, so no primary-key violation is
        // raised, caught and logged as an error.
        await context.Database.ExecuteSqlAsync(
            $"""
            MERGE [WorkCentreDismissals] WITH (HOLDLOCK) AS target
            USING (VALUES ({recordId}, {dismissedAtUtc}, {actor.SubjectId}))
                AS source ([RecordId], [DismissedAtUtc], [DismissedBySubjectId])
            ON target.[RecordId] = source.[RecordId]
            WHEN MATCHED AND target.[DismissedAtUtc] < source.[DismissedAtUtc] THEN
                UPDATE SET
                    [DismissedAtUtc] = source.[DismissedAtUtc],
                    [DismissedBySubjectId] = source.[DismissedBySubjectId]
            WHEN NOT MATCHED THEN
                INSERT ([RecordId], [DismissedAtUtc], [DismissedBySubjectId])
                VALUES (source.[RecordId], source.[DismissedAtUtc], source.[DismissedBySubjectId]);
            """,
            cancellationToken);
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
