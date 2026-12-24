using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed partial class EfImageIntakeStore
{
    /// <summary>
    /// The start of the token of a submission group a split made. No sender
    /// submits one, so it also tells such a group from a received one.
    /// </summary>
    internal const string SplitGroupTokenPrefix = "split-";

    public async Task<ImageIntakeRecord?> ProbeSplitReplayAsync(
        SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        ImageIntakeSplitRules.Validate(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await FindSplitAsync(context, request, cancellationToken);
    }

    /// <summary>
    /// Moves the chosen pictures to a group of their own and registers that
    /// group, all in one transaction. A record's pictures are its group's
    /// members, so every reader follows the move. A received file that is
    /// itself the picture moves with its membership, ordinal and receipt. An
    /// e-mail stays whole with the original, so a picture of its own gets a
    /// receipt and the picture's retained assets move to it. Every asset keeps
    /// its id and its file.
    /// </summary>
    public Task<SplitImageIntakeOutcome> SplitAsync(
        SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        ImageIntakeSplitRules.Validate(request);
        return StoreConcurrencyRetry.ExecuteAsync(
            token => SplitOnceAsync(request, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);
    }

    private async Task<SplitImageIntakeOutcome> SplitOnceAsync(
        SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // First, as every staff association takes it: a group link reads the
        // group and then locks its item, so the two would otherwise deadlock.
        await context.Database.AcquireExclusiveAppLockAsync(
            transaction,
            ManualSettlementLockResource,
            "The image split could not be serialized.",
            cancellationToken);
        var groupOrigin = nameof(UnidentifiedOriginKind.SubmissionGroup);
        // The group or the one receipt a record or an item stands on never
        // changes, so it is read before it is locked. Registration takes the
        // same group lock first.
        var source = request.Source.ImageIntakeId is { } recordId
            ? await context.ImageIntakes.Where(row => row.Id == recordId)
                .Select(row => new { GroupId = row.SubmissionGroupId, ReceiptId = row.OriginReceiptId })
                .SingleOrDefaultAsync(cancellationToken)
            : await context.UnidentifiedItems
                .Where(row => row.Id == request.Source.UnidentifiedItemId)
                .Select(row => new { GroupId = row.OriginKind == groupOrigin ? (Guid?)row.OriginId : null, ReceiptId = row.OriginId })
                .SingleOrDefaultAsync(cancellationToken);
        if (source is null)
        {
            throw NotSplittable();
        }

        var (sourceGroupId, sourceReceiptId) = (source.GroupId, source.ReceiptId);
        if (sourceGroupId is { } lockedGroupId)
        {
            await context.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM [IntakeSubmissionGroups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {lockedGroupId}",
                cancellationToken);
        }
        if (await FindSplitAsync(context, request, cancellationToken) is { } replay)
        {
            return new(replay, IsReplay: true);
        }

        var now = timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();
        ImageIntakeEntity? record = null;
        UnidentifiedItemEntity? item = null;
        if (request.Source.ImageIntakeId is { } imageIntakeId)
        {
            record = await LockSplitRecordAsync(context, imageIntakeId, request, now, cancellationToken);
        }
        else
        {
            // A resolve or a close takes only the item's lock, so the item is
            // held here too and its state cannot change before the split commits.
            item = await EfUnidentifiedStore.LockItemAsync(
                context, request.Source.UnidentifiedItemId!.Value, cancellationToken) ?? throw NotSplittable();
            if (item.State != nameof(UnidentifiedState.Open)
                || await context.ImageIntakes.AnyAsync(
                    row => sourceGroupId != null
                        ? row.SubmissionGroupId == sourceGroupId
                        : row.OriginReceiptId == sourceReceiptId,
                    cancellationToken))
            {
                throw NotSplittable();
            }
            await EfEditScopeStore.RequireUnversionedAsync(
                context, request.Source, request.Actor, request.EditLeaseToken, now, cancellationToken);
        }

        var group = sourceGroupId is null
            ? null
            : await context.IntakeSubmissionGroups.Include(row => row.Members)
                .SingleAsync(row => row.Id == sourceGroupId, cancellationToken);
        if (group is not null
            && (group.DiscardedAtUtc is not null || group.Members.Count != group.ExpectedMemberCount))
        {
            throw NotSplittable();
        }

        var chosen = await RequireSplittableAsync(
            context, group, sourceReceiptId, record, request.AssetIds, request.Actor, cancellationToken);
        var fingerprint = SplitFingerprint(request);
        var operationKey = request.OperationKey.Trim();
        var reason = request.Reason.Trim();
        var splitId = Guid.NewGuid();
        var split = new IntakeSubmissionGroupEntity
        {
            Id = splitId,
            SourceChannel = group?.SourceChannel ?? chosen[0].Receipt.SourceChannel,
            SubmissionToken = $"{SplitGroupTokenPrefix}{splitId:N}",
            ExpectedMemberCount = chosen.Length,
            Actor = request.Actor.SubjectId,
            ReceivedAtUtc = group?.ReceivedAtUtc ?? chosen[0].Receipt.ReceivedAtUtc,
            DeclaredIncidentDate = group?.DeclaredIncidentDate
        };
        context.IntakeSubmissionGroups.Add(split);
        // A received file keeps its ordinal; the pictures of an e-mail follow.
        var leaving = chosen.Where(picture => picture.Arrival == ImageArrival.ReceivedFile)
            .Select(picture => picture.Receipt.Id).ToHashSet();
        var ordinals = chosen.Where(picture => leaving.Contains(picture.Receipt.Id))
            .Select(picture => picture.Ordinal).ToHashSet();
        foreach (var member in group?.Members.Where(row => ordinals.Contains(row.Ordinal)).ToArray() ?? [])
        {
            member.GroupId = splitId;
        }
        var receipts = chosen.Where(picture => leaving.Contains(picture.Receipt.Id))
            .Select(picture => picture.Receipt).ToList();
        var evaluations = await context.IntakeEvaluations.AsNoTracking()
            .Where(row => leaving.Contains(row.ProcessedReceiptId))
            .OrderByDescending(row => row.Revision)
            .Select(row => new { row.ProcessedReceiptId, row.Id })
            .ToListAsync(cancellationToken);
        var evaluationIds = evaluations.GroupBy(row => row.ProcessedReceiptId)
            .ToDictionary(row => row.Key, row => row.First().Id);
        var nextOrdinal = ordinals.Count == 0 ? 0 : ordinals.Max() + 1;
        foreach (var picture in chosen.Where(picture => picture.Arrival == ImageArrival.InEmail))
        {
            var (receipt, evaluationId) = await AddEmailPictureReceiptAsync(
                context, picture, splitId, nextOrdinal++, now, cancellationToken);
            receipts.Add(receipt);
            evaluationIds.Add(receipt.Id, evaluationId);
        }

        var first = receipts[0];
        if (!evaluationIds.TryGetValue(first.Id, out var evaluation))
        {
            throw NotSplittable();
        }
        var (entity, custodyWorkId) = await AddRecordAsync(
            context,
            new(first.Id,
                new(EfIntakeReceiptStore.ParseSourceChannel(first.SourceChannel), first.ExternalReceiptToken),
                first.SourceHash,
                evaluation),
            splitId, request.NormalizedVehicleRegistration, request.Actor, reason, operationKey, fingerprint, now,
            cancellationToken);
        foreach (var receipt in receipts)
        {
            RegisterReceipt(
                context, receipt, entity.ImageIntakeReference, request.Actor, reason,
                $"{operationKey}:{receipt.Id:N}", fingerprint, now);
        }

        // An e-mail stays a member of the group it came in, so that group
        // changes only when a file of its own leaves it.
        if (group is not null && leaving.Count != 0)
        {
            var groupVersion = group.Version++;
            group.ExpectedMemberCount -= leaving.Count;
            AddGroupHistory(context, group, request.Actor, $"image-intake-split:{splitId:N}:from", fingerprint, now, groupVersion);
        }
        AddGroupHistory(context, split, request.Actor, $"image-intake-split:{splitId:N}:to", fingerprint, now, split.Version);
        var line = $"Images split to {entity.ImageIntakeReference}. {reason}";
        if (record is not null)
        {
            var before = record.LifecycleVersion++;
            EfEditScopeStore.Complete(context, EditScopeKind.ImageIntake, record.Id, record.LifecycleVersion);
            AddSplitEvent(context, record, "image_intake_split", request.Actor, line, before, now);
        }
        else
        {
            context.UnidentifiedHistory.Add(new()
            {
                Id = Guid.NewGuid(),
                UnidentifiedItemId = item!.Id,
                PreviousState = item.State,
                NewState = item.State,
                ActorKind = request.Actor.Kind.ToString(),
                ActorSubjectId = request.Actor.SubjectId,
                ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
                OccurredAtUtc = now,
                Reason = line,
                OperationKey = $"image-intake-split:{entity.Id:N}"
            });
        }
        AddSplitEvent(
            context, entity, "image_intake_split_from", request.Actor,
            $"Images split from {record?.ImageIntakeReference ?? item!.Reference}. {reason}",
            entity.LifecycleVersion, now);

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(Map(entity) with { PendingExternalWorkId = custodyWorkId }, IsReplay: false);
    }

    private static async Task<ImageIntakeEntity> LockSplitRecordAsync(
        PegasusDbContext context,
        Guid imageIntakeId,
        SplitImageIntakeRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ImageIntakes] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {imageIntakeId}",
            cancellationToken);
        var record = await context.ImageIntakes.SingleAsync(row => row.Id == imageIntakeId, cancellationToken);
        if (record.LifecycleVersion != request.ExpectedVersion)
        {
            throw new DbUpdateConcurrencyException("This Image Intake changed before its images were split.");
        }

        ImageIntakeLifecycleRules.RequireTransitionable(ParseState(record.LifecycleState));
        await EfEditScopeStore.RequireAsync(
            context, EditScopeKind.ImageIntake, record.Id, record.LifecycleVersion, request.ExpectedVersion,
            request.Actor, request.EditLeaseToken, now, cancellationToken);
        // A folder still being stored could take a picture the split moves.
        return record.CustodyState is null or ImageCustodyStates.Confirmed ? record : throw NotSplittable();
    }

    /// <summary>A chosen picture as its record shows it: its receipt, the asset shown and the member ordinal.</summary>
    private sealed record SplitPicture(int Ordinal, IntakeReceiptEntity Receipt, IntakeAssetRecord Image, ImageArrival Arrival);

    /// <summary>
    /// The chosen pictures in the order their record shows them, each one that
    /// may leave (<see cref="ImageIntakeSplitRules.CanLeave"/>) from a receipt
    /// with no Case. At least one picture stays.
    /// </summary>
    private static async Task<SplitPicture[]> RequireSplittableAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupEntity? group,
        Guid sourceReceiptId,
        ImageIntakeEntity? record,
        IReadOnlyList<Guid> assetIds,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var members = group is null
            ? [(Ordinal: 0, ProcessedReceiptId: sourceReceiptId)]
            : await ResolveGroupMemberReceiptsAsync(context, group.Id, cancellationToken);
        var ids = members.Select(member => member.ProcessedReceiptId).ToArray();

        // An automatic or WhatsApp association takes no settlement lock, but
        // every association moves its receipt's version on, so no picture that
        // stays or leaves can gain a Case before the split commits. Reading an
        // e-mail again takes the same lock, so it sees the split or is seen.
        var roster = JsonSerializer.Serialize(ids);
        await context.Database.ExecuteSqlAsync(
            $"""
            SELECT 1 FROM [IntakeReceipts] WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
            WHERE [Id] IN (SELECT [Id] FROM OPENJSON({roster}) WITH ([Id] uniqueidentifier '$'))
            """,
            cancellationToken);
        var receipts = await context.IntakeReceipts
            .Include(row => row.InstructionDraft)
            .Include(row => row.Assets)
            .Include(row => row.MailRouteDecision)
            .Include(row => row.MailClassificationDecision)
            .Include(row => row.ManualAssociation)
            .AsSplitQuery()
            .Where(row => ids.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id, cancellationToken);
        var linked = await context.CaseIntakeLinks.AnyAsync(row => ids.Contains(row.IntakeReceiptId), cancellationToken);
        var registered = EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered);
        if ((group is not null && members.Count != group.Members.Count) || receipts.Count != ids.Length || linked
            || receipts.Values.Any(row => row.ManualAssociation is { IsActive: true }
                || (record is null && row.Decision == registered)))
        {
            throw NotSplittable();
        }

        var pictures = new List<SplitPicture>();
        // A record shows only its registered members' pictures.
        foreach (var (ordinal, receiptId) in members.Where(member =>
            record is null || receipts[member.ProcessedReceiptId].Decision == registered))
        {
            var assets = receipts[receiptId].Assets.Select(EfIntakeReceiptStore.MapAsset).ToArray();
            pictures.AddRange(InstructionEvidenceImages.Select(assets).Select(image => new SplitPicture(
                ordinal, receipts[receiptId], image, ImageIntakeSplitRules.ArrivalOf(assets, image))));
        }

        var wanted = assetIds.ToHashSet();
        var chosen = pictures.Where(picture => wanted.Contains(picture.Image.Id)).ToArray();
        var needsSorting = EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting);
        if (chosen.Length != wanted.Count
            || chosen.Any(picture => !ImageIntakeSplitRules.CanLeave(
                    picture.Arrival, picture.Receipt.Id, record?.OriginReceiptId)
                || (record is null && (picture.Receipt.Decision != needsSorting
                    || !ImageIntakeLifecycleRules.IsImageRegistrationEligible(
                        EfIntakeReceiptStore.Map(picture.Receipt, isDuplicate: false))))))
        {
            throw NotSplittable();
        }
        if (chosen.Length == pictures.Count)
        {
            throw new ArgumentException(ImageIntakeSplitRules.NothingLeft);
        }
        foreach (var receipt in chosen.Select(picture => picture.Receipt).Distinct())
        {
            IntakeChannelPolicy.RequireSortableBy(
                actor, new(EfIntakeReceiptStore.ParseSourceChannel(receipt.SourceChannel), receipt.ExternalReceiptToken));
        }

        return chosen;
    }

    /// <summary>
    /// A receipt of its own for a picture of an e-mail, a member of the split's
    /// group, with every copy of the picture moved to it. The copy the record
    /// showed becomes the receipt's source, so the receipt reads as a picture
    /// sent by itself. It is recorded as received and evaluated when the e-mail
    /// was: nothing was received or evaluated now.
    /// </summary>
    private static async Task<(IntakeReceiptEntity Receipt, Guid EvaluationId)> AddEmailPictureReceiptAsync(
        PegasusDbContext context,
        SplitPicture picture,
        Guid splitGroupId,
        int ordinal,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (email, image) = (picture.Receipt, picture.Image);
        var emailWork = await context.IntakeWorkItems.AsNoTracking().Include(row => row.StagedReceipt)
            .SingleOrDefaultAsync(
                row => row.StagedReceipt.SourceChannel == email.SourceChannel
                    && row.StagedReceipt.ExternalReceiptToken == email.ExternalReceiptToken,
                cancellationToken);
        // While the e-mail is still being read or stored, that work names its pictures.
        if (emailWork is not { State: "completed" })
        {
            throw NotSplittable();
        }

        var receiptId = Guid.NewGuid();
        var token = SplitEmailPictures.Token(email.Id, receiptId);
        var staged = new IntakeStagedReceiptEntity
        {
            Id = Guid.NewGuid(),
            SourceFileName = image.FileName,
            MediaType = image.MediaType,
            SourceLength = image.ContentLength,
            SourceHash = image.ContentHash,
            SourceChannel = email.SourceChannel,
            ExternalReceiptToken = token,
            ReceivedAtUtc = email.ReceivedAtUtc,
            Actor = emailWork.StagedReceipt.Actor,
            StorageKey = image.StorageKey,
            StagedAtUtc = emailWork.StagedReceipt.StagedAtUtc
        };
        var receipt = new IntakeReceiptEntity
        {
            Id = receiptId,
            SourceFileName = image.FileName,
            MediaType = image.MediaType,
            SourceLength = image.ContentLength,
            SourceHash = image.ContentHash,
            SourceChannel = email.SourceChannel,
            ExternalReceiptToken = token,
            ReceivedAtUtc = email.ReceivedAtUtc,
            ProcessedAtUtc = email.ProcessedAtUtc,
            SourceReaderKey = SplitEmailPictures.ReaderKey,
            SourceReaderVersion = SplitEmailPictures.ReaderVersion,
            Decision = EfIntakeReceiptStore.ToCode(IntakeDecision.NeedsSorting),
            DecisionReason = email.DecisionReason,
            EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
            FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
            OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
        };
        var evaluation = new IntakeEvaluationEntity
        {
            Id = Guid.NewGuid(),
            StagedReceiptId = staged.Id,
            ProcessedReceiptId = receipt.Id,
            Revision = 1,
            EvaluatedAtUtc = email.ProcessedAtUtc
        };
        context.IntakeStagedReceipts.Add(staged);
        context.IntakeReceipts.Add(receipt);
        context.IntakeEvaluations.Add(evaluation);
        context.IntakeWorkItems.Add(new()
        {
            Id = Guid.NewGuid(),
            StagedReceiptId = staged.Id,
            StagedReceipt = staged,
            OperationKey = $"email-image-split:{receiptId:N}",
            State = emailWork.State,
            AttemptCount = emailWork.AttemptCount,
            DueAtUtc = emailWork.DueAtUtc,
            CompletedAtUtc = emailWork.CompletedAtUtc,
            ProcessedReceiptId = receipt.Id
        });
        context.IntakeSubmissionGroupMembers.Add(new()
        {
            Id = Guid.NewGuid(),
            GroupId = splitGroupId,
            Ordinal = ordinal,
            StagedReceiptId = staged.Id,
            SourceFileName = image.FileName,
            SourceHash = image.ContentHash,
            AddedAtUtc = now
        });

        var copies = ImageIntakeSplitRules.CopiesOf(email.Assets.Select(EfIntakeReceiptStore.MapAsset), image.ContentHash)
            .Select(asset => asset.Id).ToHashSet();
        foreach (var asset in email.Assets.Where(asset => copies.Contains(asset.Id)).ToArray())
        {
            asset.IntakeReceipt = receipt;
            if (asset.Id == image.Id)
            {
                asset.Kind = EfIntakeReceiptStore.ToCode(IntakeAssetKind.Source);
                asset.Disposition = EfIntakeReceiptStore.ToCode(IntakeAssetDisposition.Source);
            }
        }
        // What was read from the picture stays with it.
        foreach (var reading in await context.ImageVrmSuggestions
            .Where(row => copies.Contains(row.IntakeAssetId)).ToListAsync(cancellationToken))
        {
            reading.IntakeReceipt = receipt;
        }
        foreach (var reading in await context.DashboardMileageReadings
            .Where(row => copies.Contains(row.IntakeAssetId)).ToListAsync(cancellationToken))
        {
            reading.IntakeReceipt = receipt;
        }

        return (receipt, evaluation.Id);
    }

    private static async Task<ImageIntakeRecord?> FindSplitAsync(
        PegasusDbContext context, SplitImageIntakeRequest request, CancellationToken cancellationToken)
    {
        var operationKey = request.OperationKey.Trim();
        var made = await context.ImageIntakes.AsNoTracking()
            .SingleOrDefaultAsync(row => row.CreationOperationKey == operationKey, cancellationToken);
        return made is null ? null
            : FingerprintEquals(made.RequestFingerprint, SplitFingerprint(request)) ? Map(made)
            : throw new ImageIntakeOperationConflictException(made.OriginReceiptId, operationKey);
    }

    private static string SplitFingerprint(SplitImageIntakeRequest request) => Hash(string.Join(
        '|',
        "image_intake_split",
        (request.Source.ImageIntakeId ?? request.Source.UnidentifiedItemId)!.Value.ToString("N"),
        string.Join(',', request.AssetIds.Distinct().Order().Select(id => id.ToString("N"))),
        request.NormalizedVehicleRegistration,
        request.Actor.Kind.ToString(),
        request.Actor.SubjectId,
        request.Reason.Trim()));

    private static void AddSplitEvent(
        PegasusDbContext context, ImageIntakeEntity record, string eventType, ActionActor actor,
        string reason, long beforeVersion, DateTimeOffset now) =>
        context.ImageIntakeLifecycleEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            ImageIntakeId = record.Id,
            EventType = eventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = reason,
            OperationKey = $"{eventType}:{record.Id:N}:{beforeVersion.ToString(CultureInfo.InvariantCulture)}",
            RequestFingerprint = TransitionFingerprint(record.Id, eventType, actor, reason, null, null),
            OccurredAtUtc = now,
            BeforeVersion = beforeVersion,
            AfterVersion = record.LifecycleVersion
        });

    private static void AddGroupHistory(
        PegasusDbContext context, IntakeSubmissionGroupEntity group, ActionActor actor,
        string operationKey, string fingerprint, DateTimeOffset now, long beforeVersion) =>
        context.IntakeSubmissionGroupHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            Group = group,
            EventType = "submission_split",
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            OperationKey = operationKey,
            RequestFingerprint = fingerprint,
            OccurredAtUtc = now,
            BeforeVersion = beforeVersion,
            AfterVersion = group.Version
        });

    private static InvalidOperationException NotSplittable() => new(ImageIntakeSplitRules.NotOffered);

    /// <summary>
    /// The member tokens of the WhatsApp pictures a split took from the set
    /// they were sent in. Such a picture's links say nothing about the set.
    /// </summary>
    private static IQueryable<string> SplitOffTokens(PegasusDbContext db) =>
        from slot in db.IntakeSubmissionGroupMembers
        join submission in db.IntakeSubmissionGroups on slot.GroupId equals submission.Id
        join staged in db.IntakeStagedReceipts on slot.StagedReceiptId equals staged.Id
        where submission.SourceChannel == "whatsapp" && submission.SubmissionToken.StartsWith(SplitGroupTokenPrefix)
        select EF.Functions.Collate(staged.ExternalReceiptToken, PegasusDbContext.BinaryCollation);
}
