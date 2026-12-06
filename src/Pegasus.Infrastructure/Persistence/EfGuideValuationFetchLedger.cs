using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One paid ask of a guide provider for one work of a Case. A row is
/// <c>Asking</c> while its claim runs and <c>Answered</c> once figures came
/// back, with the figures; an ask that answered no figures leaves no row. A
/// work's source and month holds one <c>Asking</c> row at a time, and its
/// <c>Answered</c> rows stay as the history of what each card was priced at.
/// <see cref="WorkId"/> and the figures are null on a row answered before the
/// ledger kept them.
/// </summary>
internal sealed class GuideValuationFetchEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
    public Guid? WorkId { get; set; }
    public required string Source { get; set; }
    public DateOnly GuideMonth { get; set; }
    public required string Registration { get; set; }
    public long Mileage { get; set; }
    public required string MileageUnit { get; set; }
    public required string State { get; set; }
    public required string ClaimToken { get; set; }
    public DateTimeOffset ClaimExpiresAtUtc { get; set; }
    public DateTimeOffset? AnsweredAtUtc { get; set; }
    public decimal? RetailValue { get; set; }
    public decimal? TradeValue { get; set; }
    public required string ActorSubjectId { get; set; }
}

internal static class GuideValuationFetchModelConfiguration
{
    public const string Asking = "Asking";
    public const string Answered = "Answered";

    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<GuideValuationFetchEntity>(entity =>
        {
            var sources = string.Join(
                ", ",
                Enum.GetNames<ValuationSource>().Select(name => $"'{name}'"));
            entity.ToTable("GuideValuationFetches", table =>
            {
                table.HasCheckConstraint(
                    "CK_GuideValuationFetches_Source", $"[Source] IN ({sources})");
                table.HasCheckConstraint(
                    "CK_GuideValuationFetches_State", $"[State] IN ('{Asking}', '{Answered}')");
                table.HasCheckConstraint(
                    "CK_GuideValuationFetches_Mileage", "[Mileage] >= 0");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Source).HasMaxLength(30).IsRequired();
            entity.Property(item => item.GuideMonth).HasColumnType("date");
            entity.Property(item => item.Registration).HasMaxLength(32).IsRequired();
            entity.Property(item => item.MileageUnit).HasMaxLength(20).IsRequired();
            entity.Property(item => item.State).HasMaxLength(20).IsRequired();
            entity.Property(item => item.ClaimToken).HasMaxLength(32).IsFixedLength().IsRequired();
            entity.Property(item => item.ActorSubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.RetailValue).HasPrecision(18, 2);
            entity.Property(item => item.TradeValue).HasPrecision(18, 2);
            // One live claim per work, source and month: the guard that makes
            // two presses at once ask the provider once. A row from before the
            // ledger kept the work has none and is not held to it.
            entity.HasIndex(item => new { item.CaseId, item.WorkId, item.Source, item.GuideMonth })
                .IsUnique()
                .HasFilter($"[State] = N'{Asking}' AND [WorkId] IS NOT NULL");
            entity.HasIndex(item => new { item.CaseId, item.WorkId, item.Source, item.GuideMonth, item.AnsweredAtUtc });
            entity.HasOne<CaseEntity>()
                .WithMany()
                .HasForeignKey(item => item.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal sealed class EfGuideValuationFetchLedger(
    IDbContextFactory<PegasusDbContext> contextFactory) : IGuideValuationFetchLedger
{
    public async Task<string?> TryClaimAsync(
        GuideValuationFetchKey key,
        ActionActor actor,
        DateTimeOffset nowUtc,
        DateTimeOffset claimExpiresAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(actor);
        var token = Guid.NewGuid().ToString("N");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, key.CaseId, key.Work, cancellationToken);
        if (await RepeatsAsync(context, key, workId, cancellationToken))
        {
            return null;
        }

        var claimId = Guid.NewGuid();
        context.Set<GuideValuationFetchEntity>().Add(new GuideValuationFetchEntity
        {
            Id = claimId,
            CaseId = key.CaseId,
            WorkId = workId,
            Source = key.Source.ToString(),
            GuideMonth = key.GuideMonth,
            Registration = key.Registration,
            Mileage = key.Mileage,
            MileageUnit = key.MileageUnit,
            State = GuideValuationFetchModelConfiguration.Asking,
            ClaimToken = token,
            ClaimExpiresAtUtc = claimExpiresAtUtc,
            ActorSubjectId = actor.SubjectId
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // The work's source and month holds a claim: only a lapsed one may
            // be taken over, for this ask's own key.
            await using var retry = await contextFactory.CreateDbContextAsync(cancellationToken);
            var source = key.Source.ToString();
            var taken = await retry.Set<GuideValuationFetchEntity>()
                .Where(item => item.CaseId == key.CaseId
                    && item.WorkId == workId
                    && item.Source == source
                    && item.GuideMonth == key.GuideMonth
                    && item.State == GuideValuationFetchModelConfiguration.Asking
                    && item.ClaimExpiresAtUtc <= nowUtc)
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(item => item.Registration, key.Registration)
                        .SetProperty(item => item.Mileage, key.Mileage)
                        .SetProperty(item => item.MileageUnit, key.MileageUnit)
                        .SetProperty(item => item.ClaimToken, token)
                        .SetProperty(item => item.ClaimExpiresAtUtc, claimExpiresAtUtc)
                        .SetProperty(item => item.ActorSubjectId, actor.SubjectId),
                    cancellationToken);
            return taken == 1 ? token : null;
        }

        // The same ask can have been answered between the read and the insert
        // (its claim was the one in the way, and its row has left Asking): the
        // claim is given back and nothing is asked.
        if (await RepeatsAsync(context, key, workId, cancellationToken))
        {
            await context.Set<GuideValuationFetchEntity>()
                .Where(item => item.Id == claimId)
                .ExecuteDeleteAsync(cancellationToken);
            return null;
        }

        return token;
    }

    public async Task MarkAnsweredAsync(
        GuideValuationFetchKey key,
        string claimToken,
        decimal retailValue,
        decimal tradeValue,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await Matching(context, key)
            .Where(item => item.ClaimToken == claimToken
                && item.State == GuideValuationFetchModelConfiguration.Asking)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(item => item.State, GuideValuationFetchModelConfiguration.Answered)
                    .SetProperty(item => item.AnsweredAtUtc, nowUtc)
                    .SetProperty(item => item.RetailValue, retailValue)
                    .SetProperty(item => item.TradeValue, tradeValue),
                cancellationToken);
    }

    public async Task ReleaseAsync(
        GuideValuationFetchKey key,
        string claimToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await Matching(context, key)
            .Where(item => item.ClaimToken == claimToken
                && item.State == GuideValuationFetchModelConfiguration.Asking)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken);
        var rows = await context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.WorkId == workId
                && item.State == GuideValuationFetchModelConfiguration.Answered
                && item.RetailValue != null
                && item.TradeValue != null)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(Answer).OrderBy(answer => answer.AnsweredAtUtc)];
    }

    /// <summary>
    /// Whether the ask repeats the one its work's latest answer was asked at,
    /// read from the Case's answers of the key's source and month.
    /// </summary>
    private static async Task<bool> RepeatsAsync(
        PegasusDbContext context,
        GuideValuationFetchKey key,
        Guid workId,
        CancellationToken cancellationToken)
    {
        var source = key.Source.ToString();
        var rows = await context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(item => item.CaseId == key.CaseId
                && item.Source == source
                && item.GuideMonth == key.GuideMonth
                && item.State == GuideValuationFetchModelConfiguration.Answered)
            .ToListAsync(cancellationToken);
        return GuideValuationFetchPolicy.Repeats(
            key, workId, [.. rows.Select(Answer).OrderBy(answer => answer.AnsweredAtUtc)]);
    }

    private static GuideValuationAnswer Answer(GuideValuationFetchEntity row) => new(
        row.WorkId,
        Enum.Parse<ValuationSource>(row.Source),
        row.GuideMonth,
        row.Registration,
        row.Mileage,
        row.MileageUnit,
        row.RetailValue,
        row.TradeValue,
        row.AnsweredAtUtc ?? DateTimeOffset.MinValue);

    private static IQueryable<GuideValuationFetchEntity> Matching(
        PegasusDbContext context,
        GuideValuationFetchKey key)
    {
        var source = key.Source.ToString();
        return context.Set<GuideValuationFetchEntity>().Where(item =>
            item.CaseId == key.CaseId
            && item.Source == source
            && item.GuideMonth == key.GuideMonth
            && item.Registration == key.Registration
            && item.Mileage == key.Mileage
            && item.MileageUnit == key.MileageUnit);
    }
}
