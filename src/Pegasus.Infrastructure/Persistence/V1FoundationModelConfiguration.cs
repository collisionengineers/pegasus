using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

internal static class V1FoundationModelConfiguration
{
    private const string CorrespondenceTidyConstraint = "CK_StaffMailSendOperations_CorrespondenceTidy";
    private const string CorrespondenceTidyDueIndex = "IX_StaffMailSendOperations_CorrespondenceTidyDue";

    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<UserExternalCredentialEntity>(e =>
        {
            e.ToTable("UserExternalCredentials"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Provider, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.Provider, x.NormalizedAccountKey });
            e.Property(x => x.Provider).HasMaxLength(50); e.Property(x => x.NormalizedAccountKey).HasMaxLength(320);
            e.Property(x => x.Version).IsConcurrencyToken(); e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<IntegrationLoginEntity>(e =>
        {
            e.ToTable("IntegrationLogins"); e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Version).IsConcurrencyToken(); e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<StaffMailSendOperationEntity>(e =>
        {
            var states = string.Join(", ", Enum.GetNames<Pegasus.Core.Operations.StaffMailState>().Select(x => $"'{x}'"));
            var stages = string.Join(", ", Enum.GetNames<Pegasus.Core.Operations.StaffMailAttemptStage>().Select(x => $"'{x}'"));
            // Staff mail is sent by a member of staff or the Automation Actor;
            // no other actor kind sends it.
            e.ToTable("StaffMailSendOperations", t => { t.HasCheckConstraint("CK_StaffMailSendOperations_State", $"[State] IN ({states})"); t.HasCheckConstraint("CK_StaffMailSendOperations_AttemptStage", $"[AttemptStage] IS NULL OR [AttemptStage] IN ({stages})"); t.HasCheckConstraint("CK_StaffMailSendOperations_ActorKind", "[ActorKind] IN ('Staff', 'Automation')"); t.HasCheckConstraint("CK_StaffMailSendOperations_SecondReport", "([SecondContextId] IS NULL AND [SecondContextVersion] IS NULL) OR ([SecondContextId] IS NOT NULL AND [SecondContextVersion] > 0 AND [Purpose] = 'CaseReport' AND [SecondContextId] <> [ContextId])"); t.HasCheckConstraint(CorrespondenceTidyConstraint, "[TidiesCaseCorrespondence] = 0 OR [Purpose] IN ('CaseReport', 'TriageOutcomeReply') OR ([Purpose] = 'GeneralCorrespondence' AND [ComposeMode] IN ('Reply', 'ReplyAll'))"); }); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ActorSubjectId, x.MailboxId, x.OperationKey }).IsUnique();
            // The mail lists read the sent replies on the e-mails of one page.
            e.HasIndex(x => x.OriginalRetainedMessageId).HasFilter("[OriginalRetainedMessageId] IS NOT NULL");
            // Report sends are read by time: the Work Centre's Reports sent and every Management Report (ReportSends).
            e.HasIndex(x => new { x.Purpose, x.State, x.ObservedSentAtUtc });
            // The Case activity read joins each generation to both possible
            // report contexts. Keep the observed sends seekable in either direction.
            e.HasIndex(x => x.ContextId, "IX_StaffMailSendOperations_ReportContext")
                .IncludeProperties(x => new { x.Purpose, x.State, x.ObservedSentAtUtc, x.ProviderSentAtUtc, x.ActorKind, x.ActorSubjectId });
            e.HasIndex(x => x.SecondContextId, "IX_StaffMailSendOperations_SecondReportContext")
                .HasFilter("[SecondContextId] IS NOT NULL")
                .IncludeProperties(x => new { x.Purpose, x.State, x.ObservedSentAtUtc, x.ProviderSentAtUtc, x.ActorKind, x.ActorSubjectId });
            e.Property(x => x.ActorKind).HasConversion<string>().HasMaxLength(40);
            e.HasIndex(x => new { x.Purpose, x.State }).HasFilter("[InstructionMoveState] IS NULL");
            e.Property(x => x.InstructionMoveState).HasMaxLength(20);
            e.Property(x => x.InstructionMoveFailureCode).HasMaxLength(100);
            e.Property(x => x.InstructionMoveAttempts).HasDefaultValue(0);
            // The Delete case correspondence tidy reads the ticked, confirmed sends
            // still due, oldest Sent item first. Named, so it never stands in for another index.
            e.HasIndex(x => new { x.State, x.ObservedSentAtUtc }, CorrespondenceTidyDueIndex)
                .HasFilter("[TidiesCaseCorrespondence] = 1 AND [CorrespondenceMoveState] IS NULL");
            e.Property(x => x.CorrespondenceMoveState).HasMaxLength(20);
            e.Property(x => x.CorrespondenceMoveFailureCode).HasMaxLength(100);
            e.Property(x => x.CorrespondenceMoveAttempts).HasDefaultValue(0);
            e.Property(x => x.ViaConnector).HasDefaultValue(false);
            e.Property(x => x.ActorSubjectId).HasMaxLength(200); e.Property(x => x.OperationKey).HasMaxLength(100);
            e.Property(x => x.PayloadHash).HasMaxLength(64).IsFixedLength(); e.Property(x => x.CorrelationMarker).HasMaxLength(100);
            e.Property(x => x.ObservedSentImmutableMessageId).HasMaxLength(500).UseCollation(PegasusDbContext.BinaryCollation);
            e.Property(x => x.Purpose).HasConversion<string>().HasMaxLength(40); e.Property(x => x.ComposeMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(40); e.Property(x => x.AttemptStage).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.Version).IsConcurrencyToken(); e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<ValuationPresetEntity>(e =>
        {
            // A removed preset frees its label, as a removed Case list preset frees its name.
            e.ToTable("ValuationPresets"); e.HasKey(x => x.Id); e.HasIndex(x => x.Label).IsUnique().HasFilter("[RemovedAtUtc] IS NULL");
            e.Property(x => x.Label).HasMaxLength(200); e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.Property(x => x.SuggestedAmount).HasPrecision(18, 2);
            e.Property(x => x.Version).IsConcurrencyToken(); e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
            e.HasData(
                new ValuationPresetEntity { Id=Guid.Parse("00000000-0000-4000-8000-00000000f001"), Label="Tow bar", SuggestedAmount=300m, Active=true, Version=1, UpdatedBy="system:v1-foundation", UpdatedAtUtc=DateTimeOffset.UnixEpoch, ConcurrencyToken=Guid.Parse("00000000-0000-4000-8000-00000000f101") },
                new ValuationPresetEntity { Id=Guid.Parse("00000000-0000-4000-8000-00000000f002"), Label="PCO plated", SuggestedAmount=1500m, Active=true, Version=1, UpdatedBy="system:v1-foundation", UpdatedAtUtc=DateTimeOffset.UnixEpoch, ConcurrencyToken=Guid.Parse("00000000-0000-4000-8000-00000000f102") },
                new ValuationPresetEntity { Id=Guid.Parse("00000000-0000-4000-8000-00000000f003"), Label="Decals", SuggestedAmount=500m, Active=true, Version=1, UpdatedBy="system:v1-foundation", UpdatedAtUtc=DateTimeOffset.UnixEpoch, ConcurrencyToken=Guid.Parse("00000000-0000-4000-8000-00000000f103") },
                new ValuationPresetEntity { Id=Guid.Parse("00000000-0000-4000-8000-00000000f004"), Label="Camper conversion", SuggestedAmount=0m, Active=true, Version=1, UpdatedBy="system:v1-foundation", UpdatedAtUtc=DateTimeOffset.UnixEpoch, ConcurrencyToken=Guid.Parse("00000000-0000-4000-8000-00000000f104") },
                new ValuationPresetEntity { Id=Guid.Parse("00000000-0000-4000-8000-00000000f005"), Label="Driving tuition", SuggestedAmount=500m, Active=true, Version=1, UpdatedBy="system:v1-foundation", UpdatedAtUtc=DateTimeOffset.UnixEpoch, ConcurrencyToken=Guid.Parse("00000000-0000-4000-8000-00000000f105") });
        });
        builder.Entity<CaseListPresetEntity>(e =>
        {
            // A removed preset frees its name: nothing names a preset but the list.
            e.ToTable("CaseListPresets"); e.HasKey(x => x.Id); e.HasIndex(x => x.Name).IsUnique().HasFilter("[RemovedAtUtc] IS NULL");
            e.Property(x => x.Name).HasMaxLength(Pegasus.Core.Reports.CaseListPresetPolicy.MaximumNameLength); e.Property(x => x.UpdatedBy).HasMaxLength(200);
            e.Property(x => x.Version).IsConcurrencyToken(); e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.HasDbFunction(typeof(SqlJson).GetMethod(nameof(SqlJson.Value))!).HasName("JSON_VALUE").IsBuiltIn();
        builder.Entity<LabourRateCardEntity>(e =>
        {
            e.ToTable("LabourRateCards"); e.HasKey(x => x.Id);
            e.Property(x => x.Label).HasMaxLength(200); e.Property(x => x.PanelRate).HasPrecision(18, 2);
            e.Property(x => x.UpdatedBy).HasMaxLength(200); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<AppliedValuationSnapshotEntity>(e =>
        {
            e.ToTable("AppliedValuationSnapshots"); e.HasKey(x => x.Id); e.HasIndex(x => new { x.WorkId, x.SnapshotHash }).IsUnique();
            e.HasIndex(x => new { x.WorkId, x.AcceptedAtUtc });
            e.HasOne<CaseWorkEntity>().WithMany().HasForeignKey(x => x.WorkId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.SnapshotHash).HasMaxLength(64).IsFixedLength(); e.Property(x => x.AcceptedEngineerValue).HasPrecision(18, 2);
        });
        builder.Entity<AppliedValuationCalculationEntity>(e =>
        {
            e.ToTable("AppliedValuationCalculations"); e.HasKey(x => x.SnapshotId);
            e.HasOne<AppliedValuationSnapshotEntity>().WithOne().HasForeignKey<AppliedValuationCalculationEntity>(x => x.SnapshotId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.GuideRetailValue).HasPrecision(18, 2); e.Property(x => x.CommercialVatAmount).HasPrecision(18, 2);
            e.Property(x => x.ValueIncludingVat).HasPrecision(18, 2); e.Property(x => x.PriorTotalLossPercentage).HasPrecision(18, 2);
            e.Property(x => x.PriorTotalLossAmount).HasPrecision(18, 2); e.Property(x => x.AdditionsTotal).HasPrecision(18, 2);
            e.Property(x => x.ConditionDeduction).HasPrecision(18, 2); e.Property(x => x.Proposal).HasPrecision(18, 2);
        });
        builder.Entity<AppliedValuationAdditionEntity>(e =>
        {
            e.ToTable("AppliedValuationAdditions"); e.HasKey(x => new { x.SnapshotId, x.Ordinal });
            e.HasOne<AppliedValuationSnapshotEntity>().WithMany().HasForeignKey(x => x.SnapshotId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Label).HasMaxLength(Pegasus.Core.Assessment.ValuationCalculationPolicy.MaximumAdditionLabelLength);
            e.Property(x => x.SuggestedAmount).HasPrecision(18, 2); e.Property(x => x.Amount).HasPrecision(18, 2);
        });
        builder.Entity<GlassRepairEstimateSessionEntity>(e =>
        {
            e.ToTable("GlassRepairEstimateSessions"); e.HasKey(x => x.Id); e.HasIndex(x => x.OperationKey).IsUnique();
            e.HasOne<CaseWorkEntity>().WithMany().HasForeignKey(x => x.WorkId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ActiveAccountKey).IsUnique().HasFilter("[ActiveAccountKey] IS NOT NULL");
            e.HasIndex(x => x.CallbackDigest);
            // A stored session may name no member of staff (UserId empty), so
            // UserId carries no key to the staff accounts; its index stays.
            e.HasIndex(x => x.UserId);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(40);
            e.Property(x => x.OwnerKind).HasMaxLength(20).HasDefaultValue(GlassSessionOwner.Staff);
            e.Property(x => x.CallbackDigest).HasMaxLength(64).IsFixedLength(); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<GlassVehicleChoiceEntity>(e =>
        {
            e.ToTable("GlassVehicleChoices"); e.HasKey(x => x.CaseId);
            e.Property(x => x.Registration).HasMaxLength(32);
        });
        builder.Entity<CaseReportGenerationEntity>(e =>
        {
            e.ToTable("CaseReportGenerations"); e.HasKey(x => x.Id); e.HasIndex(x => new { x.WorkId, x.SnapshotHash }).IsUnique().HasFilter("[State] <> N'Stale'");
            e.HasOne(x => x.Work).WithMany().HasForeignKey(x => x.WorkId).OnDelete(DeleteBehavior.Restrict);
            // A generation record names its work's kind.
            e.Navigation(x => x.Work).AutoInclude();
            e.HasIndex(x => x.CaseId, "IX_CaseReportGenerations_CaseId_ReportSends")
                .IncludeProperties(x => new { x.WorkId, x.IsInitial });
            e.Property(x => x.SnapshotHash).HasMaxLength(64).IsFixedLength();
            // The figures read out of the snapshot are a second entity on the
            // same rows, required: EF makes an optional table-sharing
            // dependent's columns nullable and filters each read of it with
            // IS NOT NULL on a computed column, which their narrow indexes do
            // not carry.
            e.HasOne(x => x.Figures).WithOne()
                .HasForeignKey<CaseReportGenerationFiguresEntity>(x => x.Id);
            e.Navigation(x => x.Figures).IsRequired();
        });
        builder.Entity<CaseReportGenerationFiguresEntity>(e =>
        {
            e.ToTable("CaseReportGenerations"); e.HasKey(x => x.Id);
            // The frozen fee stands beside the snapshot, so the activity
            // reads take it from a narrow index on the Id instead of opening
            // each snapshot (#2674). Guarded by ISJSON, a snapshot that is not
            // JSON is still written and still fails where it is read. Not
            // persisted: the value is kept only in the index, so adding the
            // column rewrites no row.
            e.Property(x => x.FrozenAgreedFee)
                .HasComputedColumnSql(FrozenReportSnapshot.AgreedFeeColumnSql, stored: false);
            e.HasIndex(x => x.Id).IncludeProperties(x => new { x.FrozenAgreedFee });
            // The frozen outcome, kept the same way for the Outcomes report
            // (#2855). It has an index of its own because adding a column to
            // the fee's index would drop and re-create that index, which is
            // not an additive migration.
            e.Property(x => x.FrozenOutcome)
                .HasComputedColumnSql(FrozenReportSnapshot.OutcomeColumnSql, stored: false);
            e.HasIndex(x => x.Id, FrozenReportSnapshot.OutcomeIndex).IncludeProperties(x => new { x.FrozenOutcome });
            // The Principal API figures live in a separate covering index; the
            // JSON validity flag preserves the malformed-snapshot failure.
            e.Property(x => x.FrozenIsJson).HasComputedColumnSql("ISJSON([SnapshotJson])", stored: false);
            e.Property(x => x.FrozenOurReference).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.OurReferencePath), stored: false);
            e.Property(x => x.FrozenPanelLabour).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedPanelLabourPath), stored: false);
            e.Property(x => x.FrozenPaintLabour).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedPaintLabourPath), stored: false);
            e.Property(x => x.FrozenMaterials).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedMaterialsPath), stored: false);
            e.Property(x => x.FrozenParts).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedPartsPath), stored: false);
            e.Property(x => x.FrozenSpecialist).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedSpecialistPath), stored: false);
            e.Property(x => x.FrozenNet).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedNetPath), stored: false);
            e.Property(x => x.FrozenVat).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedVatPath), stored: false);
            e.Property(x => x.FrozenGross).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.PrintedGrossPath), stored: false);
            e.Property(x => x.FrozenEngineerValue).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.EngineerValuePath), stored: false);
            e.Property(x => x.FrozenSalvageCategory).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.SalvageCategoryPath), stored: false);
            e.Property(x => x.FrozenSalvageValue).HasComputedColumnSql(FrozenReportSnapshot.ColumnSql(FrozenReportSnapshot.SalvageValuePath), stored: false);
            e.HasIndex(x => x.Id, "IX_CaseReportGenerations_Id_PrincipalFigures")
                .IncludeProperties(x => new { x.FrozenIsJson, x.FrozenOutcome, x.FrozenOurReference, x.FrozenPanelLabour, x.FrozenPaintLabour, x.FrozenMaterials, x.FrozenParts, x.FrozenSpecialist, x.FrozenNet, x.FrozenVat, x.FrozenGross, x.FrozenEngineerValue, x.FrozenSalvageCategory, x.FrozenSalvageValue });
        });
        builder.Entity<GeneratedCaseArtifactEntity>(e =>
        {
            e.ToTable("GeneratedCaseArtifacts", t => t.HasCheckConstraint("CK_GeneratedCaseArtifacts_Custody", "[State] <> 'Confirmed' OR ([VersionId] IS NOT NULL AND [Sha256] IS NOT NULL AND [FailureCode] IS NULL)")); e.HasKey(x => x.Id); e.HasIndex(x => new { x.GenerationId, x.Kind }).IsUnique();
            e.HasIndex(x => x.OperationKey).IsUnique(); e.Property(x => x.Sha256).HasMaxLength(64).IsFixedLength();
        });
        builder.Entity<RetainedInstructionAnalysisEntity>(e =>
        {
            e.ToTable("RetainedInstructionAnalyses"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.IntakeReceiptId, x.IntakeAssetId, x.OperationKey }).IsUnique();
            e.Property(x => x.SourceSha256).HasMaxLength(64).IsFixedLength();
        });
        builder.Entity<IntakeSourceCandidateEntity>(e =>
        {
            e.ToTable("IntakeSourceCandidates", t => t.HasCheckConstraint(
                "CK_IntakeSourceCandidates_Source",
                "([DocumentVersionId] IS NOT NULL AND [IntakeAssetId] IS NULL) OR ([DocumentVersionId] IS NULL AND [IntakeAssetId] IS NOT NULL)"));
            e.HasKey(x => x.Id); e.HasIndex(x => x.AnalysisId);
            e.Property(x => x.SourceSha256).HasMaxLength(64).IsFixedLength();
        });
        builder.Entity<IntakeOcrOperationEntity>(e =>
        {
            e.ToTable("IntakeOcrOperations"); e.HasKey(x => x.Id); e.HasIndex(x => x.OperationKey).IsUnique();
            e.Property(x => x.SourceSha256).HasMaxLength(64).IsFixedLength();
            e.Property(x => x.ResponseSha256).HasMaxLength(64).IsFixedLength(); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<DocumentContentCacheEntryEntity>(e =>
        {
            e.ToTable("DocumentContentCacheEntries", t => t.HasCheckConstraint("CK_DocumentContentCacheEntries_Source", "([DocumentVersionId] IS NULL AND [IntakeAssetId] IS NOT NULL) OR ([DocumentVersionId] IS NOT NULL AND [IntakeAssetId] IS NULL)")); e.HasKey(x => x.Id);
            // One entry per source identity per kind: the content itself, and
            // each derived rendering of it. The version's index carries the
            // expiry, so the thumbnail sweep's live-entry probes seek it
            // instead of scanning the table once per image version (#2003).
            e.HasIndex(x => new { x.DocumentVersionId, x.Variant }).IsUnique().IncludeProperties(x => new { x.ExpiresAtUtc }); e.HasIndex(x => new { x.IntakeAssetId, x.Variant }).IsUnique();
            // The clean-up asks for the oldest expired entries once a minute; without this it reads every entry (#2860).
            e.HasIndex(x => x.ExpiresAtUtc).IncludeProperties(x => new { x.ReadLeaseExpiresAtUtc });
            e.Property(x => x.Variant).HasMaxLength(64).IsRequired();
            e.Property(x => x.VerifiedSha256).HasMaxLength(64).IsFixedLength(); e.Property(x => x.Version).IsConcurrencyToken();
            e.Property(x => x.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
        });
        builder.Entity<UserExternalCredentialEntity>().HasOne<PegasusIdentityUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<GlassRepairEstimateSessionEntity>().HasOne<CaseEntity>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<GlassVehicleChoiceEntity>().HasOne<CaseEntity>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<CaseReportGenerationEntity>().HasOne<CaseEntity>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<GeneratedCaseArtifactEntity>().HasOne<CaseReportGenerationEntity>().WithMany().HasForeignKey(x => x.GenerationId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<GeneratedCaseArtifactEntity>().HasOne<DocumentVersionEntity>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<RetainedInstructionAnalysisEntity>().HasOne<IntakeReceiptEntity>().WithMany().HasForeignKey(x => x.IntakeReceiptId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<RetainedInstructionAnalysisEntity>().HasOne<IntakeAssetEntity>().WithMany().HasForeignKey(x => x.IntakeAssetId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<IntakeSourceCandidateEntity>().HasOne<RetainedInstructionAnalysisEntity>().WithMany().HasForeignKey(x => x.AnalysisId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<IntakeSourceCandidateEntity>().HasOne<DocumentVersionEntity>().WithMany().HasForeignKey(x => x.DocumentVersionId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<IntakeSourceCandidateEntity>().HasOne<IntakeAssetEntity>().WithMany().HasForeignKey(x => x.IntakeAssetId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<IntakeOcrOperationEntity>().HasOne<IntakeAssetEntity>().WithMany().HasForeignKey(x => x.IntakeAssetId).OnDelete(DeleteBehavior.Restrict).IsRequired();
        builder.Entity<DocumentContentCacheEntryEntity>().HasOne<DocumentVersionEntity>().WithMany().HasForeignKey(x => x.DocumentVersionId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<DocumentContentCacheEntryEntity>().HasOne<IntakeAssetEntity>().WithMany().HasForeignKey(x => x.IntakeAssetId).OnDelete(DeleteBehavior.Restrict);
    }
}
