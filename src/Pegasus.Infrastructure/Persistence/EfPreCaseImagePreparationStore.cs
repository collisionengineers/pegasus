using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.PhotoCapture;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Crop, rotation and tags on pre-Case images, keyed by the retained intake
/// asset. Every change is recorded in the action history and is idempotent on
/// its operation key, exactly as a Case image's tag is
/// (<see cref="EfDocumentCustodyStore"/>).
/// </summary>
internal sealed class EfPreCaseImagePreparationStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IPreCaseImagePreparationStore
{
    private const string AggregateType = "intake_asset";
    internal const string CroppedEventKind = "pre_case_image_cropped";
    internal const string TaggedEventKind = "pre_case_image_tagged";
    internal const string UntaggedEventKind = "pre_case_image_untagged";

    public async Task<IReadOnlyDictionary<Guid, PreCaseImagePreparation>> ListAsync(
        IReadOnlyCollection<Guid> intakeAssetIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intakeAssetIds);
        var ids = intakeAssetIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, PreCaseImagePreparation>();
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var preparations = await context.Set<IntakeAssetPreparationEntity>().AsNoTracking()
            .Where(item => ids.Contains(item.IntakeAssetId))
            .ToDictionaryAsync(item => item.IntakeAssetId, cancellationToken);
        var tags = await ReadTagsAsync(context, ids, cancellationToken);
        return ids
            .Where(id => preparations.ContainsKey(id) || tags.Contains(id))
            .ToDictionary(id => id, id => Map(id, preparations.GetValueOrDefault(id), tags[id]));
    }

    public async Task<PreCaseImagePreparation> SaveCropAsync(
        SavePreCaseImageCropRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationKey = request.OperationKey.Trim();
        var assetId = request.IntakeAssetId.ToString("D");
        var afterJson = DocumentActionHistory.Serialize(new CropHistoryValue(
            request.IntakeAssetId,
            (int)request.Rotation,
            request.Crop.IsFull ? null : request.Crop));

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var owner = await LockPreparationAsync(context, request.IntakeAssetId, cancellationToken);
        if (await FindHistoryAsync(context, operationKey, cancellationToken) is { } replay)
        {
            DocumentActionHistory.RequireExactReplay(replay, AggregateType, assetId, CroppedEventKind, request.Actor, reason: null, afterJson);
            await transaction.CommitAsync(cancellationToken);
            return await ReadAsync(context, request.IntakeAssetId, cancellationToken);
        }

        RequireNamedOwner(request.NamedRecord, owner);
        if (owner is not null)
        {
            owner.RequireOpen();
            await EfEditScopeStore.RequireUnversionedAsync(
                context, owner.Record, request.Actor, request.EditLeaseToken, occurredAtUtc, cancellationToken);
        }
        var row = await context.Set<IntakeAssetPreparationEntity>()
            .SingleOrDefaultAsync(item => item.IntakeAssetId == request.IntakeAssetId, cancellationToken);
        if ((row?.Version ?? 0) != request.ExpectedVersion)
        {
            throw new InvalidOperationException("This image's crop changed while you were working. Reload and try again.");
        }

        var beforeJson = row is null
            ? null
            : DocumentActionHistory.Serialize(new CropHistoryValue(request.IntakeAssetId, row.RotationDegrees, CropOf(row)));
        if (row is null)
        {
            row = new IntakeAssetPreparationEntity { IntakeAssetId = request.IntakeAssetId };
            context.Add(row);
        }

        var crop = request.Crop.IsFull ? null : request.Crop;
        row.RotationDegrees = (short)request.Rotation;
        row.CropLeft = crop?.Left;
        row.CropTop = crop?.Top;
        row.CropWidth = crop?.Width;
        row.CropHeight = crop?.Height;
        row.Version = request.ExpectedVersion + 1;
        row.PreparedAtUtc = occurredAtUtc;
        row.PreparedByKind = request.Actor.Kind.ToString();
        row.PreparedBySubjectId = request.Actor.SubjectId;
        row.OperationKey = operationKey;
        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            AggregateType, assetId, CroppedEventKind, request.Actor, occurredAtUtc, operationKey,
            beforeJson: beforeJson, afterJson: afterJson));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ReadAsync(context, request.IntakeAssetId, cancellationToken);
    }

    public async Task<PreCaseImagePreparation> SetTagAsync(
        TagPreCaseImageRequest request,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operationKey = request.OperationKey.Trim();
        var assetId = request.IntakeAssetId.ToString("D");
        var eventKind = request.Applied ? TaggedEventKind : UntaggedEventKind;

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var owner = await LockPreparationAsync(context, request.IntakeAssetId, cancellationToken);
        var tag = await context.Set<ImageTagEntity>()
            .SingleOrDefaultAsync(item => item.Id == request.TagId, cancellationToken)
            ?? throw new InvalidOperationException("The image tag is unavailable.");
        var afterJson = DocumentActionHistory.Serialize(new TagHistoryValue(request.IntakeAssetId, tag.Id, tag.Name));
        if (await FindHistoryAsync(context, operationKey, cancellationToken) is { } replay)
        {
            DocumentActionHistory.RequireExactReplay(replay, AggregateType, assetId, eventKind, request.Actor, reason: null, afterJson);
            await transaction.CommitAsync(cancellationToken);
            return await ReadAsync(context, request.IntakeAssetId, cancellationToken);
        }

        RequireNamedOwner(request.NamedRecord, owner);
        if (owner is not null)
        {
            owner.RequireOpen();
            await EfEditScopeStore.RequireUnversionedAsync(
                context, owner.Record, request.Actor, request.EditLeaseToken, occurredAtUtc, cancellationToken);
        }
        var assignment = await context.Set<IntakeAssetTagEntity>()
            .SingleOrDefaultAsync(item => item.IntakeAssetId == request.IntakeAssetId && item.TagId == tag.Id, cancellationToken);
        if (request.Applied)
        {
            if (assignment is not null)
            {
                throw new InvalidOperationException("This image already carries that tag.");
            }

            context.Add(new IntakeAssetTagEntity
            {
                IntakeAssetId = request.IntakeAssetId,
                TagId = tag.Id,
                AppliedByKind = request.Actor.Kind.ToString(),
                AppliedBySubjectId = request.Actor.SubjectId,
                AppliedAtUtc = occurredAtUtc,
                OperationKey = operationKey
            });
        }
        else
        {
            if (assignment is null)
            {
                throw new InvalidOperationException("This image does not carry that tag.");
            }

            context.Remove(assignment);
        }

        context.ActionHistory.Add(DocumentActionHistory.Succeeded(
            AggregateType, assetId, eventKind, request.Actor, occurredAtUtc, operationKey, afterJson: afterJson));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await ReadAsync(context, request.IntakeAssetId, cancellationToken);
    }

    /// <summary>
    /// A pre-Case image becoming a Case document keeps what staff already made of
    /// it: the rotation and crop land on the occurrence's preparation columns and
    /// each tag becomes an occurrence tag; a photo link's image also arrives in
    /// its basket. Called inside the transaction that adds the occurrence.
    /// </summary>
    internal static async Task CopyToOccurrenceAsync(
        PegasusDbContext context,
        Guid intakeAssetId,
        DocumentOccurrenceEntity occurrence,
        CancellationToken cancellationToken)
    {
        var preparation = await context.Set<IntakeAssetPreparationEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.IntakeAssetId == intakeAssetId, cancellationToken);
        var tags = await context.Set<IntakeAssetTagEntity>().AsNoTracking()
            .Where(item => item.IntakeAssetId == intakeAssetId)
            .ToListAsync(cancellationToken);
        var arrivals = await ReadArrivalsAsync(context, [intakeAssetId], cancellationToken);
        ApplyToOccurrence(context, occurrence, preparation, tags, arrivals.GetValueOrDefault(intakeAssetId));
    }

    /// <summary>
    /// The preparation, tags and photo link arrival of several pre-Case images
    /// in three reads, for a caller that copies each onto its own occurrence
    /// with <see cref="ApplyToOccurrence"/>.
    /// </summary>
    internal static async Task<(
        IReadOnlyDictionary<Guid, IntakeAssetPreparationEntity> Preparations,
        ILookup<Guid, IntakeAssetTagEntity> Tags,
        IReadOnlyDictionary<Guid, PhotoCaptureArrival> Arrivals)> LoadForAssetsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> intakeAssetIds,
        CancellationToken cancellationToken)
    {
        if (intakeAssetIds.Count == 0)
        {
            return (
                new Dictionary<Guid, IntakeAssetPreparationEntity>(),
                Array.Empty<IntakeAssetTagEntity>().ToLookup(tag => tag.IntakeAssetId),
                new Dictionary<Guid, PhotoCaptureArrival>());
        }

        var preparations = await context.Set<IntakeAssetPreparationEntity>().AsNoTracking()
            .Where(item => intakeAssetIds.Contains(item.IntakeAssetId))
            .ToDictionaryAsync(item => item.IntakeAssetId, cancellationToken);
        var tags = await context.Set<IntakeAssetTagEntity>().AsNoTracking()
            .Where(item => intakeAssetIds.Contains(item.IntakeAssetId))
            .ToListAsync(cancellationToken);
        var arrivals = await ReadArrivalsAsync(context, intakeAssetIds, cancellationToken);
        return (preparations, tags.ToLookup(tag => tag.IntakeAssetId), arrivals);
    }

    /// <summary>
    /// What a photo link's item arrives as on the Case: its
    /// kind, for the tag it arrives with, and whether it arrives In report.
    /// </summary>
    internal sealed record PhotoCaptureArrival(PhotoCaptureItemKind Kind, bool InReportOnArrival);

    /// <summary>The photo link items the assets were received as, by asset; an asset no capture sent has none.</summary>
    private static async Task<Dictionary<Guid, PhotoCaptureArrival>> ReadArrivalsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> intakeAssetIds,
        CancellationToken cancellationToken)
    {
        // The IS NOT NULL test lets the read seek the filtered asset index.
        var ids = intakeAssetIds.Select(id => (Guid?)id).ToArray();
        var rows = await context.PhotoCaptureItems.AsNoTracking()
            .Where(item => item.IntakeAssetId != null && ids.Contains(item.IntakeAssetId))
            .Select(item => new { item.IntakeAssetId, item.Kind, item.InReportOnArrival })
            .ToListAsync(cancellationToken);
        return rows
            .DistinctBy(row => row.IntakeAssetId)
            .ToDictionary(
                row => row.IntakeAssetId!.Value,
                row => new PhotoCaptureArrival(PhotoCaptureCodes.ParseItemKind(row.Kind), row.InReportOnArrival));
    }

    internal static void ApplyToOccurrence(
        PegasusDbContext context,
        DocumentOccurrenceEntity occurrence,
        IntakeAssetPreparationEntity? preparation,
        IReadOnlyCollection<IntakeAssetTagEntity> tags,
        PhotoCaptureArrival? arrival)
    {
        if (preparation is not null)
        {
            occurrence.RotationDegrees = preparation.RotationDegrees;
            occurrence.CropLeft = preparation.CropLeft;
            occurrence.CropTop = preparation.CropTop;
            occurrence.CropWidth = preparation.CropWidth;
            occurrence.CropHeight = preparation.CropHeight;
            occurrence.PreparedBy = $"{preparation.PreparedByKind}:{preparation.PreparedBySubjectId}";
            occurrence.PreparedAtUtc = preparation.PreparedAtUtc;
        }

        foreach (var tag in tags)
        {
            context.Add(new DocumentOccurrenceTagEntity
            {
                OccurrenceId = occurrence.Id,
                TagId = tag.TagId,
                AppliedByKind = tag.AppliedByKind,
                AppliedBySubjectId = tag.AppliedBySubjectId,
                AppliedAtUtc = tag.AppliedAtUtc,
                OperationKey = $"pre-case-tag:{occurrence.Id:N}:{tag.TagId:N}"
            });
        }

        // A photo link's image arrives in its basket: another
        // vehicle's photo tagged Third party, as the routing's system work,
        // beside any tag staff already gave it, and the additional
        // information out of the report.
        var capturedImage = arrival is not null && occurrence.SemanticRole == DocumentSemanticRole.Image
            ? arrival
            : null;
        var arrivalTags = capturedImage is null
            ? []
            : PhotoCaptureStory.ArrivalTags(capturedImage.Kind)
                .Where(tagId => tags.All(tag => tag.TagId != tagId))
                .ToArray();
        foreach (var tagId in arrivalTags)
        {
            context.Add(new DocumentOccurrenceTagEntity
            {
                OccurrenceId = occurrence.Id,
                TagId = tagId,
                AppliedByKind = nameof(ActorKind.SystemWorker),
                AppliedBySubjectId = PhotoCaptureIntakeRules.RoutingActorId,
                AppliedAtUtc = occurrence.RecordedAtUtc,
                OperationKey = $"photo-capture-arrival:{occurrence.Id:N}:{tagId:N}"
            });
        }

        // An image arriving tagged Third party or Reflection starts out of
        // the report, as tagging it on the Case would leave it.
        if (tags.Any(tag => ImageTagVocabulary.TakesImageOutOfReport(tag.TagId))
            || arrivalTags.Any(ImageTagVocabulary.TakesImageOutOfReport)
            || capturedImage is { InReportOnArrival: false })
        {
            occurrence.InReport = false;
        }
    }

    /// <summary>
    /// A caller that names the record it acts on is held to the record that owns
    /// the photograph now: when Register images has resolved an Unidentified
    /// item, its Vehicle images record owns the preparation and a fresh change
    /// in the item's name is refused. Read after the exact-replay probe, so a
    /// retry of a key answered before the move is still answered. The record
    /// pages' own posts name no record and are not held.
    /// </summary>
    private static void RequireNamedOwner(IntakeRecord? named, LockedIntakeRecord? owner)
    {
        if (named is not null && owner is not null && owner.Record != named)
        {
            throw new InvalidOperationException("This record no longer holds the photograph's preparation.");
        }
    }

    private static async Task<LockedIntakeRecord?> LockPreparationAsync(
        PegasusDbContext context, Guid intakeAssetId, CancellationToken cancellationToken)
    {
        var asset = await context.IntakeAssets.AsNoTracking()
            .Where(item => item.Id == intakeAssetId)
            .Select(item => new { item.MediaType, item.IntakeReceiptId })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException("The image is unavailable.");
        if (!asset.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only an image can be cropped or tagged.");
        }

        // Discover the owner with plain reads. As in EfImageIntakeStore,
        // lock the owner by primary key first and only then the asset. Never
        // hold range locks over the owner search. When registration resolved
        // an Unidentified item, its Vehicle images record now owns the image.
        var receiptId = asset.IntakeReceiptId;
        var groups =
            from evaluation in context.IntakeEvaluations
            where evaluation.ProcessedReceiptId == receiptId
                && !context.IntakeEvaluations.Any(later => later.StagedReceiptId == evaluation.StagedReceiptId
                    && later.Revision > evaluation.Revision)
            join member in context.IntakeSubmissionGroupMembers
                on evaluation.StagedReceiptId equals member.StagedReceiptId
            select member.GroupId;
        var imageId = await context.ImageIntakes.AsNoTracking()
            .Where(item => item.OriginReceiptId == receiptId
                || (item.SubmissionGroupId.HasValue && groups.Contains(item.SubmissionGroupId.Value)
                    && context.IntakeMutationHistory.Any(history => history.IntakeReceiptId == receiptId
                        && history.EventType == "image_intake_registered")))
            .OrderByDescending(item => item.OriginReceiptId == receiptId)
            .Select(item => (Guid?)item.Id)
            .FirstOrDefaultAsync(cancellationToken);
        LockedIntakeRecord? owner = null;
        if (imageId is { } record)
        {
            owner = await LockedIntakeRecord.ReadAsync(context, IntakeRecord.VehicleImages(record), cancellationToken);
        }
        else
        {
            var itemId = await context.UnidentifiedItems.AsNoTracking()
                .Where(item => (item.OriginKind == nameof(UnidentifiedOriginKind.Receipt) && item.OriginId == receiptId)
                    || (item.OriginKind == nameof(UnidentifiedOriginKind.SubmissionGroup) && groups.Contains(item.OriginId)))
                .OrderByDescending(item => item.State == nameof(UnidentifiedState.Open))
                .Select(item => (Guid?)item.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (itemId is { } unidentified)
            {
                owner = await LockedIntakeRecord.ReadAsync(context, IntakeRecord.Unidentified(unidentified), cancellationToken);
            }
        }

        await LockImageAsync(context, intakeAssetId, cancellationToken);
        return owner;
    }

    /// <summary>
    /// Takes the image's asset row <c>UPDLOCK, HOLDLOCK</c> for the rest of
    /// the transaction, so a crop or tag of one image waits for the one before
    /// it and reads what it left.
    /// </summary>
    private static async Task LockImageAsync(PegasusDbContext context, Guid intakeAssetId, CancellationToken cancellationToken) =>
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [IntakeAssets] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {intakeAssetId}",
            cancellationToken);

    private static Task<ActionHistoryEntity?> FindHistoryAsync(
        PegasusDbContext context,
        string operationKey,
        CancellationToken cancellationToken) =>
        context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == AggregateType && item.CorrelationId == operationKey)
            .FirstOrDefaultAsync(cancellationToken);

    private static async Task<PreCaseImagePreparation> ReadAsync(
        PegasusDbContext context,
        Guid intakeAssetId,
        CancellationToken cancellationToken)
    {
        var preparation = await context.Set<IntakeAssetPreparationEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.IntakeAssetId == intakeAssetId, cancellationToken);
        var tags = await ReadTagsAsync(context, [intakeAssetId], cancellationToken);
        return Map(intakeAssetId, preparation, tags[intakeAssetId]);
    }

    private static async Task<ILookup<Guid, ImageTagAssignment>> ReadTagsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> intakeAssetIds,
        CancellationToken cancellationToken)
    {
        var rows = await (
                from assignment in context.Set<IntakeAssetTagEntity>().AsNoTracking()
                join tag in context.Set<ImageTagEntity>().AsNoTracking() on assignment.TagId equals tag.Id
                where intakeAssetIds.Contains(assignment.IntakeAssetId)
                select new { assignment.IntakeAssetId, assignment.AppliedAtUtc, Tag = tag })
            .ToListAsync(cancellationToken);
        return rows
            .OrderBy(row => row.AppliedAtUtc)
            .ThenBy(row => row.Tag.Name, StringComparer.Ordinal)
            .ToLookup(
                row => row.IntakeAssetId,
                row => new ImageTagAssignment(
                    row.Tag.Id,
                    row.Tag.Name,
                    Enum.Parse<ImageTagColour>(row.Tag.Colour),
                    row.Tag.IsBuiltIn,
                    row.AppliedAtUtc));
    }

    internal static PreCaseImagePreparation Map(
        Guid intakeAssetId,
        IntakeAssetPreparationEntity? preparation,
        IEnumerable<ImageTagAssignment> tags) =>
        new(
            intakeAssetId,
            preparation is null ? CaseAssetRotation.None : (CaseAssetRotation)preparation.RotationDegrees,
            preparation is null ? CaseAssetCrop.Full : CropOf(preparation) ?? CaseAssetCrop.Full,
            [.. tags],
            preparation?.Version ?? 0);

    private static CaseAssetCrop? CropOf(IntakeAssetPreparationEntity row) =>
        row is { CropLeft: { } left, CropTop: { } top, CropWidth: { } width, CropHeight: { } height }
            ? new CaseAssetCrop(left, top, width, height)
            : null;

    private sealed record CropHistoryValue(Guid IntakeAssetId, int RotationDegrees, CaseAssetCrop? Crop);

    private sealed record TagHistoryValue(Guid IntakeAssetId, Guid TagId, string TagName);
}
