using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One paid ask of a guide provider for a Case: its key is unique, so a key
/// is one row. A row is <c>Asking</c> while its first
/// claim runs and <c>Answered</c> once figures came back, with the figures; an
/// ask that answered no figures leaves no row. Asking a key again takes its
/// row over while it stays <c>Answered</c> (its old figures stand until the new
/// answer replaces them), which is allowed once a card of the Case holds a later
/// answer of the same source and month and no card of any work still holds it
/// (<see cref="CaseValuationEntity.PricedAtFetchId"/>): the cards have moved on
/// from this answer, as when the mileage went from A to B and is back at A. The
/// figures are null on a row answered before the ledger kept them, and such a
/// row is never asked again.
/// </summary>
internal sealed class GuideValuationFetchEntity
{
    public Guid Id { get; set; }
    public Guid CaseId { get; set; }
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

    /// <summary>The month the guide quoted the figures for; null on a row written before it was kept.</summary>
    public DateOnly? QuotedMonth { get; set; }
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
            // Typed market research is never asked of a provider, so the
            // ledger's sources stop at the ones it held before it.
            var sources = string.Join(
                ", ",
                Enum.GetValues<ValuationSource>()
                    .Where(source => source != ValuationSource.ManualMarketResearch)
                    .Select(source => $"'{source}'"));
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
            entity.Property(item => item.QuotedMonth).HasColumnType("date");
            entity.HasIndex(item => new
            {
                item.CaseId,
                item.Source,
                item.GuideMonth,
                item.Registration,
                item.Mileage,
                item.MileageUnit
            }).IsUnique();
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
        await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            // An ask at the same whole miles is one row, however its unit was
            // spelt when an older row was written.
            (key, _) = await ResolveAsync(context, key, null, cancellationToken);
            context.Set<GuideValuationFetchEntity>().Add(new GuideValuationFetchEntity
            {
                Id = Guid.NewGuid(),
                CaseId = key.CaseId,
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
                return token;
            }
            catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
            {
                // Asked before: only a lapsed claim may be taken over below.
            }
        }

        // The key is a row already: a claim that lapsed may be taken over, and
        // so may an answer the Case's cards have all moved on from: no card of
        // any work holds it, and a card of the source and month holds a later
        // answer. An answer a card still holds (an Inspection's A card stays
        // when its Audit moves on to B), one asked after the card, and one from
        // before the ledger kept the figures are never taken over.
        await using var retry = await contextFactory.CreateDbContextAsync(cancellationToken);
        var taken = await Matching(retry, key)
            .Where(item => item.ClaimExpiresAtUtc <= nowUtc
                && (item.State == GuideValuationFetchModelConfiguration.Asking
                    || (item.RetailValue != null
                        && !retry.CaseValuations.Any(card => card.PricedAtFetchId == item.Id)
                        && retry.CaseValuations.Any(card => retry.Set<GuideValuationFetchEntity>().Any(later =>
                            later.Id == card.PricedAtFetchId
                            && later.CaseId == item.CaseId
                            && later.Source == item.Source
                            && later.GuideMonth == item.GuideMonth
                            && later.AnsweredAtUtc > item.AnsweredAtUtc)))))
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(item => item.ClaimToken, token)
                    .SetProperty(item => item.ClaimExpiresAtUtc, claimExpiresAtUtc)
                    // ActorSubjectId names who got the row's figures: keep the
                    // previous actor while taking over an old Answered row, and
                    // write the new actor only when the row is Asking or when
                    // MarkAnsweredAsync commits new figures.
                    .SetProperty(
                        item => item.ActorSubjectId,
                        item => item.State == GuideValuationFetchModelConfiguration.Asking
                            ? actor.SubjectId
                            : item.ActorSubjectId),
                cancellationToken);
        return taken == 1 ? token : null;
    }

    public async Task<Guid?> MarkAnsweredAsync(
        GuideValuationFetchKey key,
        string claimToken,
        ActionActor actor,
        decimal retailValue,
        decimal tradeValue,
        DateOnly quotedMonth,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        ArgumentNullException.ThrowIfNull(actor);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        (key, var resolvedId) = await ResolveAsync(context, key, claimToken, cancellationToken);
        var marked = await Matching(context, key)
            .Where(item => item.ClaimToken == claimToken)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(item => item.State, GuideValuationFetchModelConfiguration.Answered)
                    .SetProperty(item => item.ActorSubjectId, actor.SubjectId)
                    .SetProperty(item => item.AnsweredAtUtc, nowUtc)
                    // An answered row holds no claim: it can be asked again.
                    .SetProperty(item => item.ClaimExpiresAtUtc, nowUtc)
                    .SetProperty(item => item.RetailValue, retailValue)
                    .SetProperty(item => item.TradeValue, tradeValue)
                    .SetProperty(item => item.QuotedMonth, new DateOnly(quotedMonth.Year, quotedMonth.Month, 1)),
                cancellationToken);
        // The row the claim marked is the one the key resolved to: a key is one row.
        return marked == 1 ? resolvedId : null;
    }

    public async Task ReleaseAsync(
        GuideValuationFetchKey key,
        string claimToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        (key, _) = await ResolveAsync(context, key, claimToken, cancellationToken);
        var held = Matching(context, key).Where(item => item.ClaimToken == claimToken);
        // A first ask that gave no figures leaves no row. An ask again that gave
        // none leaves the answer it was taken over from, idle once more.
        await held
            .Where(item => item.State == GuideValuationFetchModelConfiguration.Asking)
            .ExecuteDeleteAsync(cancellationToken);
        await held
            .Where(item => item.State == GuideValuationFetchModelConfiguration.Answered)
            .ExecuteUpdateAsync(
                set => set.SetProperty(item => item.ClaimExpiresAtUtc, item => item.AnsweredAtUtc!.Value),
                cancellationToken);
    }

    public async Task<IReadOnlyList<GuideValuationAnswer>> AnswersAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.State == GuideValuationFetchModelConfiguration.Answered
                && item.RetailValue != null
                && item.TradeValue != null)
            .ToListAsync(cancellationToken);
        var ids = rows.Select(row => row.Id).ToList();
        var cards = await context.CaseValuations.AsNoTracking()
            .Where(card => card.PricedAtFetchId != null && ids.Contains(card.PricedAtFetchId.Value))
            .Select(card => new { card.Id, AnswerId = card.PricedAtFetchId!.Value })
            .ToListAsync(cancellationToken);
        return
        [
            .. rows
                .OrderBy(row => row.AnsweredAtUtc)
                .Select(row => new GuideValuationAnswer(
                    row.Id,
                    Enum.Parse<ValuationSource>(row.Source),
                    row.GuideMonth,
                    row.Registration,
                    row.Mileage,
                    row.MileageUnit,
                    row.RetailValue,
                    row.TradeValue,
                    row.AnsweredAtUtc ?? DateTimeOffset.MinValue,
                    [.. cards.Where(card => card.AnswerId == row.Id).Select(card => card.Id)])),
        ];
    }

    public async Task<GuideValuationAnswer?> FindLatestAnswerByActorAsync(
        Guid caseId,
        ValuationSource source,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var sourceName = source.ToString();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.Source == sourceName
                && item.ActorSubjectId == actor.SubjectId
                && item.State == GuideValuationFetchModelConfiguration.Answered
                && item.RetailValue != null
                && item.TradeValue != null
                && !context.CaseValuations.Any(card => card.PricedAtFetchId == item.Id))
            .OrderByDescending(item => item.AnsweredAtUtc)
            .ThenByDescending(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        return new GuideValuationAnswer(
            row.Id,
            Enum.Parse<ValuationSource>(row.Source),
            row.QuotedMonth ?? row.GuideMonth,
            row.Registration,
            row.Mileage,
            row.MileageUnit,
            row.RetailValue,
            row.TradeValue,
            row.AnsweredAtUtc ?? DateTimeOffset.MinValue,
            []);
    }

    public async Task<GuideValuationAnswer?> FindClearedAnswerAsync(
        GuideValuationFetchKey key,
        CaseWorkSelector work,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        (key, _) = await ResolveAsync(context, key, null, cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, key.CaseId, work, cancellationToken);
        var row = await Matching(context, key)
            .AsNoTracking()
            .Where(item => item.State == GuideValuationFetchModelConfiguration.Answered
                && item.ClaimExpiresAtUtc <= nowUtc
                && item.RetailValue != null
                && item.TradeValue != null
                && !context.CaseValuations.Any(card => card.WorkId == workId && card.PricedAtFetchId == item.Id))
            .SingleOrDefaultAsync(cancellationToken);
        if (row?.AnsweredAtUtc is not { } answeredAtUtc
            || !await VehicleRegistrationChanges.ChangedSinceAsync(context, workId, answeredAtUtc, cancellationToken))
        {
            return null;
        }

        return new GuideValuationAnswer(
            row.Id,
            Enum.Parse<ValuationSource>(row.Source),
            row.QuotedMonth ?? row.GuideMonth,
            row.Registration,
            row.Mileage,
            row.MileageUnit,
            row.RetailValue,
            row.TradeValue,
            answeredAtUtc,
            []);
    }

    /// <summary>
    /// The key in whole miles (<see cref="GuideValuationFetchPolicy.Canonical"/>),
    /// or, when the Case already holds an ask of the same source, month,
    /// registration and whole miles written with another unit text or in
    /// kilometres, that row's own key: existing rows are not rewritten. A
    /// claim, when there is one, picks its own row among such rows. The row's id
    /// comes with it, null when the Case holds no such row.
    /// </summary>
    private static async Task<(GuideValuationFetchKey Key, Guid? RowId)> ResolveAsync(
        PegasusDbContext context,
        GuideValuationFetchKey key,
        string? claimToken,
        CancellationToken cancellationToken)
    {
        key = GuideValuationFetchPolicy.Canonical(key);
        var source = key.Source.ToString();
        var rows = await context.Set<GuideValuationFetchEntity>().AsNoTracking()
            .Where(item => item.CaseId == key.CaseId
                && item.Source == source
                && item.GuideMonth == key.GuideMonth
                && item.Registration == key.Registration)
            .ToListAsync(cancellationToken);
        var same = rows
            .Where(row => GuideValuationFetchPolicy.SameMileage(
                row.Mileage, row.MileageUnit, key.Mileage, key.MileageUnit))
            .OrderByDescending(row => claimToken is not null && row.ClaimToken == claimToken)
            .ThenByDescending(row => row.AnsweredAtUtc ?? DateTimeOffset.MinValue)
            .ThenByDescending(row => row.ClaimExpiresAtUtc)
            .FirstOrDefault();
        return same is null
            ? (key, (Guid?)null)
            : (key with { Mileage = same.Mileage, MileageUnit = same.MileageUnit }, same.Id);
    }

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
