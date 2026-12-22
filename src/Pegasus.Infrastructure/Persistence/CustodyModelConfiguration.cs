using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;

namespace Pegasus.Infrastructure.Persistence;

internal static class CustodyModelConfiguration
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CaseDocumentEntity>(entity =>
        {
            entity.ToTable("CaseDocuments", table =>
            {
                table.HasCheckConstraint(
                    "CK_CaseDocuments_CustodyFolder",
                    "[CustodyFolder] IN (N'case', N'audit')");
                // The Case's folder has one subfolder; the Audit's a. folder has none.
                table.HasCheckConstraint(
                    "CK_CaseDocuments_CustodySubfolder",
                    "[CustodySubfolder] IS NULL OR ([CustodySubfolder] = N'market-research' AND [CustodyFolder] = N'case')");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.CustodyFolder)
                .HasMaxLength(20)
                .IsRequired()
                .HasDefaultValue(CaseCustodyFolders.Case);
            entity.Property(value => value.CustodySubfolder).HasMaxLength(40);
            entity.Property(value => value.SourceOccurrenceIdentity).HasMaxLength(512).IsRequired();
            entity.Property(value => value.Ordinal).IsRequired();
            entity.HasIndex(value => new { value.CaseId, value.SourceOccurrenceIdentity }).IsUnique();
            entity.HasIndex(value => new { value.CaseId, value.Ordinal }).IsUnique();
            entity.Property(value => value.SeriesIdentity).HasMaxLength(512);
            entity.HasIndex(value => new { value.CaseId, value.SeriesIdentity });
            entity.HasOne<CaseEntity>().WithMany().HasForeignKey(value => value.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<CaseImageFilingEntity>(entity =>
        {
            entity.ToTable("CaseImageFilings", table =>
            {
                table.HasCheckConstraint("CK_CaseImageFilings_Release",
                    "[ReleasedAtUtc] IS NULL OR [OwnsHash] = 0");
                table.HasCheckConstraint("CK_CaseImageFilings_Override",
                    "([OverriddenAtUtc] IS NULL AND [OverriddenBy] IS NULL) OR "
                    + "([OverriddenAtUtc] IS NOT NULL AND [OverriddenBy] IS NOT NULL "
                    + "AND [OwnsHash] = 0 AND [ReleasedAtUtc] IS NULL AND ([IntakeAssetId] IS NOT NULL OR [StagedReceiptId] IS NOT NULL))");
                table.HasCheckConstraint("CK_CaseImageFilings_Version",
                    "[VersionId] IS NULL OR [OwnsHash] = 1 OR [OverriddenAtUtc] IS NOT NULL OR [ReleasedAtUtc] IS NOT NULL");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.OperationKey).HasMaxLength(CaseImageFiling.MaximumOperationKeyLength).IsRequired();
            entity.Property(value => value.Sha256).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(value => value.RequestFingerprint).HasMaxLength(64).IsFixedLength();
            entity.Property(value => value.OverriddenBy).HasMaxLength(256);
            // A worker returning from Box must still hold the same reservation.
            entity.Property(value => value.ReleasedAtUtc).IsConcurrencyToken();
            entity.Property(value => value.VersionId).IsConcurrencyToken();
            entity.Property(value => value.IntakeAssetId).IsConcurrencyToken();
            entity.Property(value => value.OverriddenAtUtc).IsConcurrencyToken();
            entity.HasIndex(value => new { value.CaseId, value.OperationKey }).IsUnique();
            entity.HasIndex(value => new { value.CaseId, value.Sha256 })
                .IsUnique().HasFilter("[OwnsHash] = 1");
            entity.HasIndex(value => value.IntakeAssetId).HasFilter("[IntakeAssetId] IS NOT NULL");
            entity.HasIndex(value => value.StagedReceiptId).HasFilter("[StagedReceiptId] IS NOT NULL");
            entity.HasIndex(value => value.VersionId).IsUnique().HasFilter("[VersionId] IS NOT NULL");
            entity.HasOne<CaseEntity>().WithMany().HasForeignKey(value => value.CaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<IntakeAssetEntity>().WithMany().HasForeignKey(value => value.IntakeAssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<IntakeStagedReceiptEntity>().WithMany().HasForeignKey(value => value.StagedReceiptId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentVersionEntity>().WithMany().HasForeignKey(value => value.VersionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DocumentVersionEntity>(entity =>
        {
            entity.ToTable("DocumentVersions", table =>
            {
                table.HasCheckConstraint("CK_DocumentVersions_Version", "[Version] > 0");
                table.HasCheckConstraint("CK_DocumentVersions_ContentLength", "[ContentLength] >= 0");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.FileName).HasMaxLength(255).IsRequired();
            entity.Property(value => value.MediaType).HasMaxLength(128).IsRequired();
            entity.Property(value => value.Sha256).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(value => value.BoxFileId).HasMaxLength(200);
            entity.Property(value => value.BoxVersionId).HasMaxLength(200);
            entity.Property(value => value.PendingContentStorageKey).HasMaxLength(200);
            entity.Property(value => value.CustodyStatus).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(value => value.CreatedBy).HasMaxLength(256).IsRequired();
            entity.Property(value => value.RemovalReason).HasMaxLength(2000);
            entity.Property(value => value.RemovalOperationKey).HasMaxLength(256);
            entity.Property(value => value.RecognisedEstimateProvider)
                .HasMaxLength(Pegasus.Core.Assessment.EstimatePolicy.MaximumNameLength);
            entity.HasIndex(value => new { value.DocumentId, value.Version }).IsUnique();
            // Whether Pegasus already holds a picture is asked by its hash alone,
            // for every set of pictures a chat sends before anything is created
            // for it: a seek by hash, with the Document and custody state beside it.
            entity.HasIndex(value => value.Sha256)
                .IncludeProperties(value => new { value.DocumentId, value.CustodyStatus });
            // The thumbnail sweep scans only recent, live image versions.
            // Seek its rolling age bound without walking older document history.
            entity.HasIndex(value => new { value.CreatedAtUtc, value.Id })
                .HasFilter("[CustodyStatus] = N'Confirmed' AND [IsCurrent] = 1 AND [IsLogicallyRemoved] = 0")
                .IncludeProperties(value => new
                {
                    value.DocumentId,
                    value.ContentLength,
                    value.MediaType,
                    value.Sha256
                });
            // The pending-custody sweep runs every minute and reads only the
            // versions still waiting to be filed; the filter keeps the index
            // as small as that handful.
            entity.HasIndex(value => value.CustodyStatus)
                .HasFilter("[CustodyStatus] = N'Pending'")
                .IncludeProperties(value => new { value.PendingContentStorageKey });
            entity.HasOne<CaseDocumentEntity>().WithMany().HasForeignKey(value => value.DocumentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DocumentOccurrenceEntity>(entity =>
        {
            entity.ToTable("DocumentOccurrences", table =>
            {
                table.HasCheckConstraint("CK_DocumentOccurrences_Rotation", "[RotationDegrees] IN (0, 90, 180, 270)");
                table.HasCheckConstraint("CK_DocumentOccurrences_Crop", "([CropLeft] IS NULL AND [CropTop] IS NULL AND [CropWidth] IS NULL AND [CropHeight] IS NULL) OR ([CropLeft] BETWEEN 0 AND 1 AND [CropTop] BETWEEN 0 AND 1 AND [CropWidth] > 0 AND [CropWidth] <= 1 AND [CropHeight] > 0 AND [CropHeight] <= 1 AND [CropLeft] + [CropWidth] <= 1 AND [CropTop] + [CropHeight] <= 1)");
                table.HasCheckConstraint(
                    "CK_DocumentOccurrences_OriginalReportReadState",
                    "[OriginalReportReadState] IS NULL OR [OriginalReportReadState] IN (N'Read', N'NotRecognised', N'AwaitingOcr', N'Unreadable')");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.SemanticRole).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(value => value.Source).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(value => value.SourceOccurrenceIdentity).HasMaxLength(512).IsRequired();
            entity.Property(value => value.OperationKey).HasMaxLength(256).IsRequired();
            entity.Property(value => value.Ordinal).IsRequired();
            entity.Property(value => value.CropLeft).HasPrecision(8, 7);
            entity.Property(value => value.CropTop).HasPrecision(8, 7);
            entity.Property(value => value.CropWidth).HasPrecision(8, 7);
            entity.Property(value => value.CropHeight).HasPrecision(8, 7);
            entity.Property(value => value.PreparedBy).HasMaxLength(200);
            entity.Property(value => value.OriginalReportReadState).HasConversion<string>().HasMaxLength(20);
            entity.HasIndex(value => new { value.CaseId, value.OperationKey }).IsUnique();
            entity.HasIndex(value => new { value.CaseId, value.DocumentId });
            // The Case's paged document list reads newest first by this key.
            entity.HasIndex(value => new { value.CaseId, value.RecordedAtUtc, value.Id })
                .IsDescending(false, true, true);
            // A Case's documents of one type, as the Not ready queue's
            // blockers probe them for each listed Case (#2674): the version
            // and the source come with the key, so no probe scans the table.
            entity.HasIndex(value => new { value.CaseId, value.SemanticRole })
                .IncludeProperties(value => new { value.VersionId, value.Source });
            // The marked reports the Worker has still to read, found on its
            // timer without walking every document.
            entity.HasIndex(value => value.OriginalReportReadState)
                .HasFilter("[SemanticRole] = N'AuditReport'")
                .IncludeProperties(value => new { value.CaseId, value.VersionId });
            entity.HasOne<CaseEntity>().WithMany().HasForeignKey(value => value.CaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CaseDocumentEntity>().WithMany().HasForeignKey(value => value.DocumentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<DocumentVersionEntity>().WithMany().HasForeignKey(value => value.VersionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OriginalReportValueEntity>(entity =>
        {
            entity.ToTable("OriginalReportValues", table =>
            {
                table.HasCheckConstraint("CK_OriginalReportValues_Position", "[Position] >= 0");
                table.HasCheckConstraint(
                    "CK_OriginalReportValues_RecordedByKind",
                    "[RecordedByKind] IN (N'Staff', N'Automation')");
            });
            entity.HasKey(value => new { value.OccurrenceId, value.FieldPath, value.Position });
            entity.Property(value => value.FieldPath).HasMaxLength(60).IsRequired();
            entity.Property(value => value.Value).HasMaxLength(200);
            entity.Property(value => value.Label).HasMaxLength(OriginalReportFields.MaximumLabelLength);
            entity.Property(value => value.RecordedByKind).HasMaxLength(20).IsRequired();
            entity.Property(value => value.RecordedBy).HasMaxLength(200).IsRequired();
            entity.HasOne<DocumentOccurrenceEntity>().WithMany().HasForeignKey(value => value.OccurrenceId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ImageTagEntity>(entity =>
        {
            entity.ToTable("ImageTags");
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Name).HasMaxLength(40).IsRequired();
            entity.Property(value => value.NormalizedName).HasMaxLength(40).IsRequired();
            entity.Property(value => value.Colour).HasMaxLength(20).IsRequired();
            entity.Property(value => value.CreatedBy).HasMaxLength(200).IsRequired();
            entity.Property(value => value.CreateOperationKey).HasMaxLength(100).IsRequired();
            entity.Property(value => value.Version).IsConcurrencyToken();
            entity.HasIndex(value => value.NormalizedName).IsUnique();
            entity.HasIndex(value => value.CreateOperationKey).IsUnique();
        });

        modelBuilder.Entity<DocumentOccurrenceTagEntity>(entity =>
        {
            entity.ToTable("DocumentOccurrenceTags");
            entity.HasKey(value => new { value.OccurrenceId, value.TagId });
            entity.Property(value => value.AppliedByKind).HasMaxLength(32).IsRequired();
            entity.Property(value => value.AppliedBySubjectId).HasMaxLength(200).IsRequired();
            entity.Property(value => value.OperationKey).HasMaxLength(100).IsRequired();
            entity.HasIndex(value => value.TagId);
            entity.HasOne<DocumentOccurrenceEntity>().WithMany().HasForeignKey(value => value.OccurrenceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ImageTagEntity>().WithMany().HasForeignKey(value => value.TagId).OnDelete(DeleteBehavior.Restrict);
        });

    }
}
