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
    /// Moves the chosen pictures' membership to a group of their own and
    /// registers that group, all in one transaction. A record's pictures are
    /// its group's members, so every reader follows the move. The members keep
    /// their ordinals, receipts and files.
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
        // The group a record or an item stands on never changes, so it is read
        // before it is locked. Registration takes the same lock first.
        var groupId = request.Source.ImageIntakeId is { } recordId
            ? await context.ImageIntakes.Where(row => row.Id == recordId)
                .Select(row => row.SubmissionGroupId).SingleOrDefaultAsync(cancellationToken)
            : await context.UnidentifiedItems
                .Where(row => row.Id == request.Source.UnidentifiedItemId && row.OriginKind == groupOrigin)
                .Select(row => (Guid?)row.OriginId).SingleOrDefaultAsync(cancellationToken);
        if (groupId is not { } sourceGroupId)
        {
            throw NotSplittable();
        }

        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [IntakeSubmissionGroups] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {sourceGroupId}",
            cancellationToken);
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
                || await context.ImageIntakes.AnyAsync(row => row.SubmissionGroupId == sourceGroupId, cancellationToken))
            {
                throw NotSplittable();
            }
        }

        var group = await context.IntakeSubmissionGroups.Include(row => row.Members)
            .SingleAsync(row => row.Id == sourceGroupId, cancellationToken);
        if (group.DiscardedAtUtc is not null || group.Members.Count != group.ExpectedMemberCount)
        {
            throw NotSplittable();
        }

        var chosen = await RequireSplittableAsync(context, group, record, request.ReceiptIds, request.Actor, cancellationToken);
        var fingerprint = SplitFingerprint(request);
        var operationKey = request.OperationKey.Trim();
        var reason = request.Reason.Trim();
        var splitId = Guid.NewGuid();
        var split = new IntakeSubmissionGroupEntity
        {
            Id = splitId,
            SourceChannel = group.SourceChannel,
            SubmissionToken = $"{SplitGroupTokenPrefix}{splitId:N}",
            ExpectedMemberCount = chosen.Count,
            Actor = request.Actor.SubjectId,
            ReceivedAtUtc = group.ReceivedAtUtc,
            DeclaredIncidentDate = group.DeclaredIncidentDate
        };
        context.IntakeSubmissionGroups.Add(split);
        var ordinals = chosen.Select(row => row.Ordinal).ToHashSet();
        foreach (var member in group.Members.Where(row => ordinals.Contains(row.Ordinal)).ToArray())
        {
            member.GroupId = splitId;
        }
        var groupVersion = group.Version++;
        group.ExpectedMemberCount -= chosen.Count;

        var first = chosen[0].Receipt;
        var evaluation = await context.IntakeEvaluations.AsNoTracking()
            .Where(row => row.ProcessedReceiptId == first.Id)
            .OrderByDescending(row => row.Revision)
            .Select(row => (Guid?)row.Id)
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw NotSplittable();
        var (entity, custodyWorkId) = await AddRecordAsync(
            context,
            new(first.Id,
                new(EfIntakeReceiptStore.ParseSourceChannel(first.SourceChannel), first.ExternalReceiptToken),
                first.SourceHash,
                evaluation),
            splitId, request.NormalizedVehicleRegistration, request.Actor, reason, operationKey, fingerprint, now,
            cancellationToken);
        foreach (var (_, receipt) in chosen)
        {
            RegisterReceipt(
                context, receipt, entity.ImageIntakeReference, request.Actor, reason,
                $"{operationKey}:{receipt.Id:N}", fingerprint, now);
        }

        AddGroupHistory(context, group, request.Actor, $"image-intake-split:{splitId:N}:from", fingerprint, now, groupVersion);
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

    /// <summary>
    /// The chosen members in ordinal order, each a received file that is one
    /// picture with no Case. A record keeps the picture it was registered
    /// from, which carries its Case link; an item keeps at least one.
    /// </summary>
    private static async Task<IReadOnlyList<(int Ordinal, IntakeReceiptEntity Receipt)>> RequireSplittableAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupEntity group,
        ImageIntakeEntity? record,
        IReadOnlyList<Guid> receiptIds,
        ActionActor actor,
        CancellationToken cancellationToken)
    {
        var members = await ResolveGroupMemberReceiptsAsync(context, group.Id, cancellationToken);
        var ids = members.Select(member => member.ProcessedReceiptId).ToArray();
        var wanted = receiptIds.ToHashSet();
        if (!wanted.IsSubsetOf(ids) || (record is not null && wanted.Contains(record.OriginReceiptId)))
        {
            throw NotSplittable();
        }

        // An automatic or WhatsApp association takes no settlement lock, but
        // every association moves its receipt's version on, so no picture that
        // stays or leaves can gain a Case before the split commits.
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
        var decision = EfIntakeReceiptStore.ToCode(
            record is null ? IntakeDecision.NeedsSorting : IntakeDecision.ImageIntakeRegistered);
        if (members.Count != group.Members.Count || receipts.Count != ids.Length || linked
            || receipts.Values.Any(row => row.ManualAssociation is { IsActive: true }
                || (record is null && row.Decision == EfIntakeReceiptStore.ToCode(IntakeDecision.ImageIntakeRegistered)))
            || wanted.Any(id => receipts[id].Decision != decision
                || !ImageIntakeSplitRules.IsOnePicture(receipts[id].Assets.Select(EfIntakeReceiptStore.MapAsset))
                || (record is null && !ImageIntakeLifecycleRules.IsImageRegistrationEligible(
                    EfIntakeReceiptStore.Map(receipts[id], isDuplicate: false)))))
        {
            throw NotSplittable();
        }
        if (!receipts.Values.Any(row => !wanted.Contains(row.Id)
            && InstructionEvidenceImages.Select(row.Assets.Select(EfIntakeReceiptStore.MapAsset)).Count != 0))
        {
            throw new ArgumentException(ImageIntakeSplitRules.NothingLeft);
        }
        foreach (var receipt in receipts.Values.Where(row => wanted.Contains(row.Id)))
        {
            IntakeChannelPolicy.RequireSortableBy(
                actor, new(EfIntakeReceiptStore.ParseSourceChannel(receipt.SourceChannel), receipt.ExternalReceiptToken));
        }

        return [.. members.Where(member => wanted.Contains(member.ProcessedReceiptId))
            .Select(member => (member.Ordinal, receipts[member.ProcessedReceiptId]))];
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
        string.Join(',', request.ReceiptIds.Distinct().Order().Select(id => id.ToString("N"))),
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
