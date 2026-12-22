using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One paid history check answer no save has recorded yet. The key is the Case
/// and the registration asked, so an answer for one registration is never read
/// for another. The save that records it deletes it
/// (<see cref="EfCaseAssessmentStore"/>).
/// </summary>
internal sealed class VehicleHistoryCheckAnswerEntity
{
    public Guid CaseId { get; set; }
    public required string Registration { get; set; }
    public required string AnswerJson { get; set; }
    public DateTimeOffset AnsweredAtUtc { get; set; }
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
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var json = await context.VehicleHistoryCheckAnswers.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.Registration == registration)
            .Select(item => item.AnswerJson)
            .SingleOrDefaultAsync(cancellationToken);
        return json is null
            ? null
            : JsonSerializer.Deserialize<VehicleHistoryCheckResult>(json, JsonOptions)
                ?? throw new InvalidDataException("The kept vehicle history answer is invalid.");
    }

    public async Task<bool> IsRecordedAsync(
        Guid caseId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var recorded = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId && item.OperationKey == operationKey)
            .Select(item => new { item.Reason })
            .SingleOrDefaultAsync(cancellationToken);
        if (recorded is null)
        {
            return false;
        }

        return recorded.Reason == RunVehicleHistoryCheck.Reason
            ? true
            : throw new CaseOperationConflictException(caseId, operationKey);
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
        context.VehicleHistoryCheckAnswers.Add(new()
        {
            CaseId = caseId,
            Registration = registration,
            AnswerJson = JsonSerializer.Serialize(answer, JsonOptions),
            AnsweredAtUtc = timeProvider.GetUtcNow(),
        });
        try
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 })
        {
            // Another check of the same registration answered first; its answer is kept.
        }
    }
}
