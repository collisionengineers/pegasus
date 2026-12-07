using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

internal static class WorkMileageModelConfiguration
{
    internal const int OccurrenceMaxLength = 100;

    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<WorkMileageCandidateEntity>(entity =>
        {
            entity.ToTable("WorkMileageCandidates");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SourceKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.SourceIdentity).HasMaxLength(500).IsRequired();
            entity.Property(item => item.DataSourceKind).HasMaxLength(100);
            entity.Property(item => item.DataSourceLabel).HasMaxLength(500);
            entity.Property(item => item.Occurrence).HasMaxLength(OccurrenceMaxLength).IsRequired();
            entity.Property(item => item.Unit).HasMaxLength(40);
            entity.Property(item => item.RawText).HasMaxLength(2000);
            entity.Property(item => item.ReadingDateSource).HasMaxLength(40);
            entity.Property(item => item.Qualifier).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Registration).HasMaxLength(40);
            entity.Property(item => item.PolicyKey).HasMaxLength(100).IsRequired();
            entity.HasIndex(item => new { item.WorkId, item.SourceKind, item.SourceIdentity, item.Occurrence }).IsUnique();
            entity.HasOne<CaseWorkEntity>().WithMany().HasForeignKey(item => item.WorkId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<WorkMileageDecisionEntity>(entity =>
        {
            entity.ToTable("WorkMileageDecisions");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.CheckOutcome).HasMaxLength(40).IsRequired();
            entity.Property(item => item.CheckReason).HasMaxLength(100);
            entity.Property(item => item.CheckVerdict).HasMaxLength(40);
            entity.Property(item => item.Decision).HasMaxLength(40).IsRequired();
            entity.Property(item => item.DecisionReason).HasMaxLength(100);
            entity.HasIndex(item => new { item.CandidateId, item.Sequence }).IsUnique();
            entity.HasOne<WorkMileageCandidateEntity>().WithMany().HasForeignKey(item => item.CandidateId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<WorkMileageEmptyStateEntity>(entity =>
        {
            entity.ToTable("WorkMileageEmptyStates");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Reason).HasMaxLength(100).IsRequired();
            entity.HasIndex(item => item.WorkId);
            entity.HasOne<CaseWorkEntity>().WithMany().HasForeignKey(item => item.WorkId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
