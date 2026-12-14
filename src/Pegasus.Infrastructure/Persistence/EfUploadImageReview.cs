using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfUploadImageReview(
    IDbContextFactory<PegasusDbContext> factory,
    IIntakeArtifactStore artifacts,
    ICaseArtifactCustody custody) : IUploadImageReview
{
    public async Task<IReadOnlyList<UploadImageOffer>> ListAsync(
        Guid surfaceId, bool group, ActionActor actor, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var offers = await Offers(context, surfaceId, group)
            .OrderBy(row => row.FileName).ThenBy(row => row.FilingId)
            .ToArrayAsync(cancellationToken);
        return offers.Select(row => new UploadImageOffer(row.FilingId, row.CaseId, row.Reference, row.Version,
            row.IsTriage, row.FileName, row.StagedReceiptId, row.AssetId, row.Overridden)).ToArray();
    }

    public async Task<IReadOnlyList<string>> FilesAlreadyHeldAsync(
        IReadOnlyCollection<Guid> receiptIds, Guid? caseId, CancellationToken cancellationToken)
    {
        if (receiptIds.Count == 0)
        {
            return [];
        }
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var omitted = context.Set<CaseImageFilingEntity>().Where(row =>
            !row.OwnsHash && row.ReleasedAtUtc == null && row.OverriddenAtUtc == null
            && (caseId == null || row.CaseId == caseId));
        var linked =
            from file in context.IntakeAssets
            join decision in omitted on file.Id equals decision.IntakeAssetId
            where receiptIds.Contains(file.IntakeReceiptId)
                && (caseId != null || context.IntakeManualAssociations.Any(link =>
                    link.IntakeReceiptId == file.IntakeReceiptId && link.CaseId == decision.CaseId && link.IsActive)
                    || context.CaseIntakeLinks.Any(link =>
                        link.IntakeReceiptId == file.IntakeReceiptId && link.CaseId == decision.CaseId)
                    || context.ImageIntakes.Any(image => image.MergedIntoCaseId == decision.CaseId
                        && (image.OriginReceiptId == file.IntakeReceiptId
                            || context.IntakeSubmissionGroupMembers.Any(member => member.GroupId == image.SubmissionGroupId
                                && context.IntakeWorkItems.Any(work => work.StagedReceiptId == member.StagedReceiptId
                                    && work.ProcessedReceiptId == file.IntakeReceiptId)))))
            select new { file.FileName, decision.Id };
        var discarded =
            from work in context.IntakeWorkItems
            join stage in context.IntakeStagedReceipts on work.StagedReceiptId equals stage.Id
            join decision in omitted on stage.Id equals decision.StagedReceiptId
            where work.ProcessedReceiptId.HasValue && receiptIds.Contains(work.ProcessedReceiptId.Value)
                && decision.IntakeAssetId == null && decision.OperationKey.StartsWith("discard:")
                && context.IntakeSubmissionGroupMembers.Any(member => member.StagedReceiptId == stage.Id
                    && member.Group.DiscardedAtUtc != null && member.Group.DiscardOperationKey!.StartsWith("upload-superseded:"))
            select new { FileName = stage.SourceFileName, decision.Id };
        return await linked.Concat(discarded).OrderBy(row => row.FileName).ThenBy(row => row.Id)
            .Select(row => row.FileName).ToArrayAsync(cancellationToken);
    }

    public async Task OverrideAsync(UploadImageOverride command, Guid caseId, long expectedVersion,
        ActionActor actor, CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var offer = await Offers(context, command.SurfaceId, command.Group)
            .SingleOrDefaultAsync(row => row.FilingId == command.FilingId && row.CaseId == caseId, cancellationToken)
            ?? throw new IntakeOperationConflictException();
        var content = await artifacts.ReadAsync(offer.StorageKey, cancellationToken)
            ?? throw new FileNotFoundException("The uploaded image is unavailable.");
        await using var stream = DocumentContentCachePublisherExtensions.StreamOf(content);
        var operation = Operation(offer.FilingId);
        var result = await custody.RetainAsync(new(actor, caseId, null, operation, operation, offer.FileName,
            offer.MediaType, offer.ContentLength, offer.Hash, stream, DocumentSemanticRole.Image,
            DocumentSource.StaffUpload, expectedVersion, RetainedStorageKey: offer.StorageKey,
            Override: command), cancellationToken);
        if (result.Disposition is not (CaseArtifactCustodyDisposition.Confirmed or CaseArtifactCustodyDisposition.Pending))
        {
            throw new IntakeOperationConflictException();
        }
    }

    // Called inside custody's transaction while holding the destination lock.
    // Re-read membership and the live association, including an automatic
    // discard, before the one authorised version and the decision are saved.
    internal static async Task ConfirmOverrideAsync(PegasusDbContext context, CaseMutationGuard authority,
        CaseImageFilingEntity decision, CaseArtifactCustodyRequest request,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var command = request.Override ?? throw new IntakeOperationConflictException();
        if (request.Actor.Kind != ActorKind.Staff || decision.OwnsHash || decision.OverriddenAtUtc.HasValue
            || request.ExpectedCaseVersion is not { } expected || decision.Id != command.FilingId
            || request.OperationKey != Operation(decision.Id) || request.OccurrenceIdentity != request.OperationKey
            || !await Offers(context, command.SurfaceId, command.Group)
                .AnyAsync(row => row.FilingId == decision.Id && row.CaseId == authority.Case.Id, cancellationToken))
        {
            throw new IntakeOperationConflictException();
        }
        await authority.RequireStaffAuthorityAsync(context, request.Actor, expected, command.EditLeaseToken,
            now, anyLifecycleState: true, cancellationToken);
        decision.OverriddenAtUtc = now;
        decision.OverriddenBy = request.Actor.SubjectId;
        authority.CompleteStaffMutation(context);
    }

    private static string Operation(Guid filingId) => $"case-image-override:{filingId:N}";

    private sealed class Offer
    {
        public Guid FilingId { get; init; }
        public Guid CaseId { get; init; }
        public required string Reference { get; init; }
        public long Version { get; init; }
        public bool IsTriage { get; init; }
        public bool Overridden { get; init; }
        public Guid StagedReceiptId { get; init; }
        public Guid? AssetId { get; init; }
        public required string FileName { get; init; }
        public required string MediaType { get; init; }
        public required string Hash { get; init; }
        public required string StorageKey { get; init; }
        public long ContentLength { get; init; }
    }

    private static IQueryable<Offer> Offers(PegasusDbContext db, Guid surfaceId, bool group)
    {
        var stages = db.IntakeStagedReceipts.Where(stage => stage.SourceChannel == "manual_upload");
        stages = group
            ? stages.Where(stage => db.IntakeSubmissionGroupMembers.Any(member =>
                member.GroupId == surfaceId && member.StagedReceiptId == stage.Id))
            : stages.Where(stage => stage.Id == surfaceId && !db.IntakeSubmissionGroupMembers.Any(member =>
                member.StagedReceiptId == stage.Id && member.Group.ExpectedMemberCount > 1));

        var automated = EfIntakeMutationStore.AutomatedLinks(db);
        // Separate equality joins let each branch use its filtered index.
        // A staged choice ceases to be stage-only when preparation binds it.
        var filings = db.Set<CaseImageFilingEntity>().Where(row => !row.OwnsHash && row.ReleasedAtUtc == null);
        var processed =
            from stage in stages
            join asset in db.IntakeAssets on stage.WorkItem!.ProcessedReceiptId equals asset.IntakeReceiptId
            join filing in filings on asset.Id equals filing.IntakeAssetId
            where filing.IntakeAssetId != null
            select new { stage, asset = (IntakeAssetEntity?)asset, filing };
        var staged =
            from stage in stages
            join filing in filings on stage.Id equals filing.StagedReceiptId
            from asset in db.IntakeAssets.Where(file => stage.WorkItem != null
                && file.IntakeReceiptId == stage.WorkItem.ProcessedReceiptId && file.Kind == "source").DefaultIfEmpty()
            where filing.StagedReceiptId != null && filing.IntakeAssetId == null
            select new { stage, asset = (IntakeAssetEntity?)asset, filing };
        return from match in processed.Concat(staged)
               let stage = match.stage
               let asset = match.asset
               let filing = match.filing
               join destination in db.Cases on filing.CaseId equals destination.Id
               from workflow in db.CaseWorkflows.Where(row => row.CaseId == destination.Id).DefaultIfEmpty()
               from triage in db.Triage.Where(row => row.CaseId == destination.Id).DefaultIfEmpty()
               where (workflow != null && workflow.ArchivedAtUtc == null || triage != null)
                   && (filing.OperationKey.StartsWith("discard:")
                       && db.IntakeSubmissionGroupMembers.Any(member => member.StagedReceiptId == stage.Id
                           && member.Group.DiscardedAtUtc != null
                           && member.Group.DiscardOperationKey!.StartsWith("upload-superseded:"))
                       || asset != null && !filing.OperationKey.StartsWith("discard:")
                           && (filing.OperationKey.StartsWith("upload:") || filing.OperationKey.StartsWith("case-intake:"))
                           && db.IntakeManualAssociations.Any(link => link.IntakeReceiptId == asset.IntakeReceiptId
                               && link.CaseId == destination.Id && link.IsActive)
                           && !automated.Any(link => link.IntakeReceiptId == asset.IntakeReceiptId)
                           && !db.UnidentifiedItems.Any(item => item.OriginId == asset.IntakeReceiptId
                               || db.IntakeSubmissionGroupMembers.Any(member =>
                                   member.StagedReceiptId == stage.Id && member.GroupId == item.OriginId)))
               select new Offer
               {
                   FilingId = filing.Id,
                   Overridden = filing.OverriddenAtUtc != null,
                   CaseId = destination.Id,
                   Reference = destination.Reference,
                   Version = workflow != null ? workflow.Version : triage.Version,
                   IsTriage = triage != null,
                   StagedReceiptId = stage.Id,
                   AssetId = filing.IntakeAssetId,
                   FileName = asset != null ? asset.FileName : stage.SourceFileName,
                   MediaType = asset != null ? asset.MediaType : stage.MediaType,
                   Hash = filing.Sha256,
                   StorageKey = asset != null ? asset.StorageKey : stage.StorageKey,
                   ContentLength = asset != null ? asset.ContentLength : stage.SourceLength
               };
    }
}
