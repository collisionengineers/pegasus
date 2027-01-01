using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The time one person's last rundown of one source covered up to. The source
/// is an approved mailbox's address or WhatsApp, and the row goes with the
/// account, so there is no foreign key.
/// </summary>
internal sealed class StaffRundownEntity
{
    public Guid StaffId { get; set; }
    public required string Source { get; set; }
    public DateTimeOffset CoveredToUtc { get; set; }
    public DateTimeOffset RecordedAtUtc { get; set; }
}

internal static class StaffRundownModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<StaffRundownEntity>(entity =>
        {
            entity.ToTable("StaffRundowns");
            entity.HasKey(item => new { item.StaffId, item.Source });
            entity.Property(item => item.Source).HasMaxLength(StaffRundownPolicy.SourceMaxLength);
        });
    }
}

internal sealed class EfStaffRundownStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IStaffRundownStore
{
    public async Task<StaffRundownMarker?> FindAsync(
        Guid staffId,
        string source,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.StaffRundowns.AsNoTracking()
            .Where(item => item.StaffId == staffId && item.Source == source)
            .Select(item => new StaffRundownMarker(item.CoveredToUtc, item.RecordedAtUtc))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<StaffRundownMailboxRead?> FindMailboxReadAsync(
        string mailboxAddress,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.ApprovedInboxPollStates.AsNoTracking()
            .Where(item => context.ApprovedMailboxes.Any(
                mailbox => mailbox.Id == item.ApprovedMailboxId && mailbox.Address == mailboxAddress))
            .Select(item => new StaffRundownMailboxRead(item.LastCompletedAtUtc, item.LastFailureCode != null))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<StaffRundownRecorded> RecordAsync(
        Guid staffId,
        string source,
        DateTimeOffset fromUtc,
        DateTimeOffset coveredToUtc,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The marker's row, or the gap its first record would fill, is read
        // under the first lock, so two records of one marker queue here and the
        // second is judged against the time the first wrote.
        var row = await context.StaffRundowns
            .FromSqlInterpolated(
                $"SELECT * FROM [StaffRundowns] WITH (UPDLOCK, HOLDLOCK) WHERE [StaffId] = {staffId} AND [Source] = {source}")
            .SingleOrDefaultAsync(cancellationToken);
        var moved = StaffRundownPolicy.Moves(row?.CoveredToUtc, fromUtc, coveredToUtc);
        if (row is null)
        {
            row = new StaffRundownEntity
            {
                StaffId = staffId,
                Source = source,
                CoveredToUtc = coveredToUtc,
                RecordedAtUtc = recordedAtUtc
            };
            context.StaffRundowns.Add(row);
        }
        else if (moved)
        {
            row.CoveredToUtc = coveredToUtc;
            row.RecordedAtUtc = recordedAtUtc;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(source, row.CoveredToUtc, row.RecordedAtUtc, moved);
    }
}
