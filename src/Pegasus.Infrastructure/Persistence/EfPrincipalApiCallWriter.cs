using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One permanent, insert-only row per <see cref="PrincipalApiCall"/>. The key
/// id is the one presented, not a reference to the credential: a reset
/// replaces the credential's key and the earlier calls keep theirs.
/// </summary>
internal sealed class PrincipalApiCallEntity
{
    public Guid Id { get; set; }
    public Guid PrincipalId { get; set; }
    public required string KeyId { get; set; }
    public DateTimeOffset CalledAtUtc { get; set; }
    public required string Route { get; set; }
    /// <summary>Empty on a call recorded before the column existed.</summary>
    public string? RequestTarget { get; set; }
    public int StatusCode { get; set; }
    public int DurationMilliseconds { get; set; }
}

internal static class PrincipalApiCallModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<PrincipalApiCallEntity>(entity =>
        {
            entity.ToTable("PrincipalApiCalls");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.KeyId)
                .HasMaxLength(PrincipalCredentialPolicy.KeyIdLength)
                .IsFixedLength()
                .IsRequired();
            entity.Property(item => item.Route).HasMaxLength(200).IsRequired();
            entity.Property(item => item.RequestTarget).HasMaxLength(PrincipalApiCall.RequestTargetMaxLength);
            entity.HasOne<PrincipalEntity>()
                .WithMany()
                .HasForeignKey(item => item.PrincipalId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(item => new { item.PrincipalId, item.CalledAtUtc });
        });
    }
}

internal sealed class EfPrincipalApiCallWriter(IDbContextFactory<PegasusDbContext> contextFactory)
    : IPrincipalApiCallWriter
{
    public async Task AppendAsync(PrincipalApiCall answered, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answered);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.PrincipalApiCalls.Add(new PrincipalApiCallEntity
        {
            Id = Guid.NewGuid(),
            PrincipalId = answered.PrincipalId,
            KeyId = answered.KeyId,
            CalledAtUtc = answered.CalledAtUtc,
            Route = answered.Route,
            RequestTarget = answered.RequestTarget,
            StatusCode = answered.StatusCode,
            DurationMilliseconds = (int)answered.Duration.TotalMilliseconds
        });
        await context.SaveChangesAsync(cancellationToken);
    }
}
