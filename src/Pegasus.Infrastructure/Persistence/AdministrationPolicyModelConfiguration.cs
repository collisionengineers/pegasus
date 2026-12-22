using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal static class AdministrationPolicyModelConfiguration
{
    internal const string WorkflowPolicyKey = "case-workflow";
    internal static readonly Guid InitialInstructionsMailboxId =
        Guid.Parse("49f47eb9-c5b0-464f-b8f0-8c90ba061728");

    /// <summary>The photo link Send page's starting mode before it was a setting: guided, as the capture tables write it.</summary>
    internal static readonly string PhotoLinkStartModeDefault = PhotoCaptureCodes.ToCode(PhotoCaptureMode.Guided);

    /// <summary>The lifetimes Send offered before they were a setting, in days, comma separated.</summary>
    internal static readonly string PhotoLinkLifetimesOfferedDefault = string.Join(',', CaptureLimits.LifetimeDays);

    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<WorkflowConfigurationEntity>(entity =>
        {
            entity.ToTable("WorkflowConfigurations", table =>
            {
                table.HasCheckConstraint(
                    "CK_WorkflowConfigurations_ChaseIntervalDays", "[ChaseIntervalDays] BETWEEN 1 AND 365");
                table.HasCheckConstraint(
                    "CK_WorkflowConfigurations_TargetDays",
                    "[UnidentifiedTargetDays] BETWEEN 0 AND 365 AND [TriageTargetDays] BETWEEN 0 AND 365 AND [HeldTargetDays] BETWEEN 0 AND 365 AND [ReviewTargetDays] BETWEEN 0 AND 365 AND [AiDraftTargetDays] BETWEEN 0 AND 365");
                // Core holds the kept days to 1-14; the table allows a month so
                // widening the rule needs no schema change.
                table.HasCheckConstraint(
                    "CK_WorkflowConfigurations_WhatsAppRetentionDays", "[WhatsAppRetentionDays] BETWEEN 1 AND 30");
                // Send starts on one of the two modes, with one of the
                // lifetimes a link may have: no new numbers.
                table.HasCheckConstraint(
                    "CK_WorkflowConfigurations_PhotoLinkStartMode",
                    $"[PhotoLinkStartMode] IN ({PhotoCaptureCodes.SqlList(PhotoCaptureCodes.Modes)})");
                table.HasCheckConstraint(
                    "CK_WorkflowConfigurations_PhotoLinkDefaultLifetimeDays",
                    $"[PhotoLinkDefaultLifetimeDays] IN ({string.Join(", ", CaptureLimits.LifetimeDays)})");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).HasMaxLength(100);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.Property(item => item.ChaseIntervalDays).HasDefaultValue(7);
            entity.Property(item => item.UnidentifiedTargetDays).HasDefaultValue(0);
            entity.Property(item => item.TriageTargetDays).HasDefaultValue(1);
            entity.Property(item => item.HeldTargetDays).HasDefaultValue(7);
            entity.Property(item => item.ReviewTargetDays).HasDefaultValue(1);
            entity.Property(item => item.AiDraftTargetDays).HasDefaultValue(1);
            entity.Property(item => item.WhatsAppRetentionDays).HasDefaultValue(14);
            entity.Property(item => item.WhatsAppAutoIngestLinkedChatImages).HasDefaultValue(true);
            entity.Property(item => item.PhotoLinkStartMode).HasMaxLength(10).HasDefaultValue(PhotoLinkStartModeDefault);
            entity.Property(item => item.PhotoLinkStartLiveCameraOnly).HasDefaultValue(true);
            entity.Property(item => item.PhotoLinkStartOriginals).HasDefaultValue(true);
            entity.Property(item => item.PhotoLinkLifetimesOffered).HasMaxLength(20).HasDefaultValue(PhotoLinkLifetimesOfferedDefault);
            entity.Property(item => item.PhotoLinkDefaultLifetimeDays).HasDefaultValue(CaptureLimits.DefaultLifetimeDays);
            entity.HasData(new WorkflowConfigurationEntity
            {
                Id = WorkflowPolicyKey,
                Version = 1
            });
        });

        builder.Entity<WorkflowProfileEntity>(entity =>
        {
            entity.ToTable("WorkflowProfiles", table =>
            {
                table.HasCheckConstraint("CK_WorkflowProfiles_Name", "[Name] <> ''");
                table.HasCheckConstraint("CK_WorkflowProfiles_Version", "[Version] > 0");
                table.HasCheckConstraint("CK_WorkflowProfiles_CreateAuditPrompt",
                    "[CreateAuditPrompt] IN (N'never', N'always', N'on_total_loss')");
                table.HasCheckConstraint("CK_WorkflowProfiles_StandaloneAuditPrompt",
                    "[StandaloneAuditPrompt] IN (N'never', N'always', N'on_total_loss')");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Id).ValueGeneratedNever();
            entity.Property(item => item.Name).HasMaxLength(WorkflowProfile.MaximumNameLength).IsRequired();
            entity.Property(item => item.CreateAuditPrompt).HasMaxLength(20).IsRequired()
                .HasDefaultValue(CreateAuditPrompts.Never);
            entity.Property(item => item.StandaloneAuditPrompt).HasMaxLength(20).IsRequired()
                .HasDefaultValue(CreateAuditPrompts.Never);
            entity.Property(item => item.Version).IsConcurrencyToken();
            // The database's collation makes capitals no difference to a name.
            entity.HasIndex(item => item.Name).IsUnique();
            // A row states all nine switches: the columns have no default, so
            // one left out is refused rather than turned on.
            entity.HasData(new WorkflowProfileEntity
            {
                Id = WorkflowProfile.DefaultId,
                Name = WorkflowProfile.DefaultName,
                Version = 1,
                RequireClaimantName = true,
                RequireClaimNumber = true,
                RequireVehicleRegistration = true,
                RequireVehicleMake = true,
                RequireVehicleModel = true,
                RequireVehicleMileage = true,
                RequireIncidentDate = true,
                RequireInspectionAddress = true,
                RequireImages = true
            });
        });

        // A row for each insurer Core recognises; the page changes a setting and adds no insurer.
        builder.Entity<ThirdPartyInsurerEntity>(entity =>
        {
            entity.ToTable("ThirdPartyInsurers", table =>
            {
                table.HasCheckConstraint("CK_ThirdPartyInsurers_Version", "[Version] > 0");
                table.HasCheckConstraint("CK_ThirdPartyInsurers_AuditReports",
                    "[AuditReports] IN (N'allow', N'total_loss', N'never')");
            });
            entity.HasKey(item => item.Name);
            entity.Property(item => item.Name).HasMaxLength(100);
            entity.Property(item => item.AuditReports).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasData(new ThirdPartyInsurerEntity
            {
                Name = ThirdPartyInsurers.Hastings,
                AuditReports = ClaimSourceAuditReportsPolicy.NeverCode,
                Version = 1
            });
        });

        builder.Entity<ApprovedMailboxEntity>(entity =>
        {
            entity.ToTable("ApprovedMailboxes", table =>
            {
                table.HasCheckConstraint("CK_ApprovedMailboxes_MailboxGeneration", "[MailboxGeneration] >= 0");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Address).HasMaxLength(320).IsRequired();
            entity.Property(item => item.MailboxIdentity).HasMaxLength(100);
            entity.Property(item => item.InboxFolderIdentity).HasMaxLength(200);
            entity.Property(item => item.SentFolderIdentity).HasMaxLength(200);
            entity.HasIndex(item => item.Address).IsUnique();
            // A supplied Graph identity is exclusive to one approved mailbox.
            entity.HasIndex(item => item.MailboxIdentity)
                .IsUnique()
                .HasFilter("[MailboxIdentity] IS NOT NULL");
            // The seeded row remains inactive until its Graph identities are saved.
            entity.HasData(new ApprovedMailboxEntity
            {
                Id = InitialInstructionsMailboxId,
                Address = PrincipalMailRoutePolicy.StaffForwardMailboxAddress,
                AllowIncoming = true,
                MailboxGeneration = 1,
                Version = 1
            });
        });

        builder.Entity<ApprovedMailboxSubscriptionEntity>(entity =>
        {
            entity.ToTable("ApprovedMailboxSubscriptions");
            entity.HasKey(item => item.ApprovedMailboxId);
            entity.Property(item => item.SubscriptionId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Resource).HasMaxLength(500).IsRequired();
            entity.Property(item => item.LifecycleState).HasMaxLength(40).IsRequired();
            entity.Property(item => item.LastMaintenanceFailureCode).HasMaxLength(100);
            entity.Property(item => item.Generation).HasDefaultValue(0L);
            entity.HasIndex(item => item.SubscriptionId).IsUnique();
            entity.HasIndex(item => item.ExpiresAtUtc);
            entity.HasOne(item => item.ApprovedMailbox)
                .WithOne()
                .HasForeignKey<ApprovedMailboxSubscriptionEntity>(item => item.ApprovedMailboxId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
