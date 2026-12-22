using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The last paid history check answer for a Case and registration. The key is
/// the Case and the registration asked, so an answer for one registration is
/// never read for another. The save that records it sets the version it made
/// (<see cref="EfCaseAssessmentStore"/>).
/// </summary>
internal sealed class VehicleHistoryCheckAnswerEntity
{
    public Guid CaseId { get; set; }
    public required string Registration { get; set; }
    public required string AnswerJson { get; set; }
    public DateTimeOffset AnsweredAtUtc { get; set; }

    /// <summary>The Case version the first save that recorded it made; none while it waits.</summary>
    public long? RecordedCaseVersion { get; set; }
}

internal static class VehicleHistoryCheckAnswerModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<VehicleHistoryCheckAnswerEntity>(entity =>
        {
            entity.ToTable("VehicleHistoryCheckAnswers");
            entity.HasKey(item => new { item.CaseId, item.Registration });
            entity.Property(item => item.Registration).HasMaxLength(32).IsRequired();
            entity.Property(item => item.AnswerJson).IsRequired();
            entity.HasOne<CaseEntity>()
                .WithMany()
                .HasForeignKey(item => item.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}

internal sealed class EfVehicleHistoryCheckAnswers(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IVehicleHistoryCheckAnswers
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IAsyncDisposable> HoldAsync(
        Guid caseId,
        string registration,
        CancellationToken cancellationToken) =>
        await SqlSessionAppLock.AcquireAsync(
            contextFactory,
            $"pegasus:vehicle-history:{caseId:D}:{registration}",
            "vehicle history check lock",
            cancellationToken);

    public async Task<VehicleHistoryCheckResult?> FindAsync(
        Guid caseId,
        string registration,
        long observedVersion,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var json = await context.VehicleHistoryCheckAnswers.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.Registration == registration
                && (item.RecordedCaseVersion == null || item.RecordedCaseVersion > observedVersion))
            .Select(item => item.AnswerJson)
            .SingleOrDefaultAsync(cancellationToken);
        return json is null
            ? null
            : JsonSerializer.Deserialize<VehicleHistoryCheckResult>(json, JsonOptions)
                ?? throw new InvalidDataException("The kept vehicle history answer is invalid.");
    }

    public async Task<bool> IsRecordedAsync(
        SaveAssessmentRequest check,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(check);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await CaseOperationReplay.FindAsync(
            context,
            check.CaseId,
            check.OperationKey,
            EfCaseAssessmentStore.RequestHash(check),
            cancellationToken);
    }

    public async Task KeepAsync(
        Guid caseId,
        string registration,
        VehicleHistoryCheckResult answer,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);
        ArgumentNullException.ThrowIfNull(answer);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var kept = await context.VehicleHistoryCheckAnswers
            .SingleOrDefaultAsync(item => item.CaseId == caseId && item.Registration == registration, cancellationToken);
        if (kept is null)
        {
            kept = new() { CaseId = caseId, Registration = registration, AnswerJson = "" };
            context.VehicleHistoryCheckAnswers.Add(kept);
        }

        kept.AnswerJson = JsonSerializer.Serialize(answer, JsonOptions);
        kept.AnsweredAtUtc = timeProvider.GetUtcNow();
        kept.RecordedCaseVersion = null;
        await context.SaveChangesAsync(cancellationToken);
    }
}
