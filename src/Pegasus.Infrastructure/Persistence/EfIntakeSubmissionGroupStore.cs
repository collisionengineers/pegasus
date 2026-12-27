using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfIntakeSubmissionGroupStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IIntakeSubmissionGroupStore
{
    public async Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(
        int maximumItems,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var emptyFields = EfIntakeReceiptStore.SerializeFields([]);
        var groupOrigin = nameof(UnidentifiedOriginKind.SubmissionGroup);
        var receiptOrigin = nameof(UnidentifiedOriginKind.Receipt);
        var manualChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload);
        var photoCaptureChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.PhotoCapture);
        var whatsAppChannel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var staffActorKind = nameof(ActorKind.Staff);
        var eligible = from submissionGroup in context.IntakeSubmissionGroups
                       join member in context.IntakeSubmissionGroupMembers on submissionGroup.Id equals member.GroupId
                       join work in context.IntakeWorkItems on member.StagedReceiptId equals work.StagedReceiptId
                       join receipt in context.IntakeReceipts on work.ProcessedReceiptId equals (Guid?)receipt.Id
                       where submissionGroup.DiscardedAtUtc == null
                           && (submissionGroup.ExpectedMemberCount > 1
                               || submissionGroup.SourceChannel == manualChannel
                               || submissionGroup.SourceChannel == photoCaptureChannel
                               || submissionGroup.SourceChannel == whatsAppChannel)
                           && work.State == "completed"
                           && receipt.Decision == "needs_sorting"
                           && receipt.InstructionDraft == null && receipt.FieldsJson == emptyFields
                           && !context.UnidentifiedItems.Any(item => item.OriginKind == groupOrigin && item.OriginId == submissionGroup.Id)
                           && !context.UnidentifiedItems.Any(item => item.OriginKind == receiptOrigin && item.OriginId == receipt.Id)
                           && !context.IntakeManualAssociations.Any(association => association.IntakeReceiptId == receipt.Id && association.IsActive)
                           && !context.CaseIntakeLinks.Any(link => link.IntakeReceiptId == receipt.Id)
                           && (submissionGroup.SourceChannel != manualChannel
                               || !context.IntakeSubmissionGroupMembers.Any(sibling =>
                                   sibling.GroupId == submissionGroup.Id
                                   && context.IntakeWorkItems.Any(siblingWork =>
                                       siblingWork.StagedReceiptId == sibling.StagedReceiptId
                                       && siblingWork.ProcessedReceiptId != null
                                       && (context.IntakeManualAssociations.Any(association =>
                                               association.IntakeReceiptId == siblingWork.ProcessedReceiptId.Value
                                               && (association.IsActive || association.ActorKind == staffActorKind))
                                           || (!context.IntakeManualAssociations.Any(association =>
                                                   association.IntakeReceiptId == siblingWork.ProcessedReceiptId.Value)
                                               && context.CaseIntakeLinks.Any(link =>
                                                   link.IntakeReceiptId == siblingWork.ProcessedReceiptId.Value))))))
                       select new { submissionGroup.Id, submissionGroup.ReceivedAtUtc, submissionGroup.SourceChannel, submissionGroup.ImageMatchDeclinedAtUtc, ReceiptId = receipt.Id, member.Ordinal };
        var candidates = await eligible.ToArrayAsync(cancellationToken);
        var receiptIds = candidates.Select(candidate => candidate.ReceiptId).Distinct().ToArray();
        var receipts = receiptIds.Length == 0
            ? new Dictionary<Guid, IntakeReceiptEntity>()
            : (await context.IntakeReceipts.AsNoTracking()
                    .Include(receipt => receipt.Assets)
                    .Include(receipt => receipt.MailClassificationDecision)
                    .Include(receipt => receipt.MailRouteDecision)
                    .AsSplitQuery()
                    .Where(receipt => receiptIds.Contains(receipt.Id))
                    .ToArrayAsync(cancellationToken))
                .ToDictionary(receipt => receipt.Id);
        // Any member of a photo link's batch drives its group
        // (PhotoCaptureIntakeRules.RoutesWithItsGroup, which the sweep asks).
        var orderedGroups = candidates
            .Where(candidate => receipts.TryGetValue(candidate.ReceiptId, out var receipt)
                && (receipt.SourceChannel == photoCaptureChannel
                    || ImageIntakeLifecycleRules.IsImageAutomationEligible(
                        EfIntakeReceiptStore.Map(receipt, isDuplicate: false))))
            .GroupBy(item => new { item.Id, item.ReceivedAtUtc, item.SourceChannel, item.ImageMatchDeclinedAtUtc })
            .OrderBy(group => group.Key.ReceivedAtUtc)
            .ThenBy(group => group.Key.Id)
            .ToArray();

        // A mixed manual group whose image members are all already on one
        // common Case while a non-image sibling remains open for staff is not
        // discarded; skip it here so it does not spin the minute sweep.
        var results = new List<Guid>(Math.Min(maximumItems, orderedGroups.Length));
        foreach (var group in orderedGroups)
        {
            if (results.Count >= maximumItems)
            {
                break;
            }

            if (group.Key.SourceChannel == manualChannel && group.Key.ImageMatchDeclinedAtUtc is null)
            {
                var groupMembers = await context.IntakeSubmissionGroupMembers.AsNoTracking()
                    .Where(item => item.GroupId == group.Key.Id)
                    .Select(item => new { item.StagedReceiptId, item.SourceHash })
                    .ToArrayAsync(cancellationToken);
                var stagedIds = groupMembers.Select(member => member.StagedReceiptId).ToArray();
                var groupReceiptIds = await context.IntakeWorkItems.AsNoTracking()
                    .Where(item => stagedIds.Contains(item.StagedReceiptId)
                        && item.ProcessedReceiptId != null)
                    .Select(item => item.ProcessedReceiptId!.Value)
                    .ToArrayAsync(cancellationToken);
                var imageHashes = group
                    .Select(item => receipts[item.ReceiptId].SourceHash)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var allHashes = groupMembers
                    .Select(item => item.SourceHash)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (allHashes.Length > imageHashes.Length)
                {
                    var coverage = await EfImageIntakeStore.FindCommonCaseCoverageAsync(
                        context,
                        imageHashes,
                        allHashes,
                        groupReceiptIds,
                        cancellationToken);
                    if (coverage is { CoversAllMembers: false })
                    {
                        continue;
                    }
                }
            }

            results.Add(group.OrderBy(item => item.Ordinal).Select(item => item.ReceiptId).First());
        }

        return results;
    }

    public async Task<IntakeSubmissionGroup?> GetAsync(
        Guid groupId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var read = await ReadWithStoreClock(context.IntakeSubmissionGroups.Where(item => item.Id == groupId))
            .SingleOrDefaultAsync(cancellationToken);
        return read is null ? null : await MapAsync(context, read.Group, read.ReadAtUtc, cancellationToken);
    }

    public async Task<IntakeSubmissionGroup?> FindAsync(
        IntakeSourceChannel channel,
        string submissionToken,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var read = await ReadWithStoreClock(context.IntakeSubmissionGroups.Where(
                item => item.SourceChannel == EfIntakeReceiptStore.ToCode(channel)
                    && item.SubmissionToken == submissionToken))
            .SingleOrDefaultAsync(cancellationToken);
        return read is null ? null : await MapAsync(context, read.Group, read.ReadAtUtc, cancellationToken);
    }

    /// <summary>
    /// The group row with the SQL server's clock beside it, in the same
    /// statement: EF translates <see cref="DateTimeOffset.UtcNow"/> in a
    /// projection to <c>SYSUTCDATETIME()</c>, so no clock of this process is
    /// read.
    /// </summary>
    private static IQueryable<GroupRead> ReadWithStoreClock(IQueryable<IntakeSubmissionGroupEntity> groups) =>
        groups.AsNoTracking().Select(item => new GroupRead(item, DateTimeOffset.UtcNow));

    private sealed record GroupRead(IntakeSubmissionGroupEntity Group, DateTimeOffset ReadAtUtc);

    public async Task<IntakeSubmissionGroup?> FindForMemberSourceAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIdentity);
        // GroupedIntakeMemberToken owns the token convention; this lookup
        // just tries each parent candidate it names. The bare-token
        // candidate is what lets an ordinal-0 member — which carries the
        // parent token verbatim — find its own group.
        foreach (var parentToken in GroupedIntakeMemberToken.ParentTokenCandidates(
            sourceIdentity.ExternalReceiptToken))
        {
            var group = await FindAsync(sourceIdentity.Channel, parentToken, cancellationToken);
            if (group is null)
            {
                continue;
            }

            // The token carries the member's ordinal, and a split keeps it. A
            // group without that ordinal may have had the picture split off,
            // so its membership, not its token, then names its group.
            return group.Members.Any(member => string.Equals(
                    GroupedIntakeMemberToken.Create(parentToken, member.Ordinal),
                    sourceIdentity.ExternalReceiptToken, StringComparison.Ordinal))
                ? group
                : await FindByMembershipAsync(sourceIdentity, cancellationToken) ?? group;
        }

        return null;
    }

    private async Task<IntakeSubmissionGroup?> FindByMembershipAsync(
        IntakeSourceIdentity sourceIdentity,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var channel = EfIntakeReceiptStore.ToCode(sourceIdentity.Channel);
        var groupId = await (
            from staged in context.IntakeStagedReceipts.AsNoTracking()
            join member in context.IntakeSubmissionGroupMembers.AsNoTracking() on staged.Id equals member.StagedReceiptId
            where staged.SourceChannel == channel && staged.ExternalReceiptToken == sourceIdentity.ExternalReceiptToken
            select (Guid?)member.GroupId).SingleOrDefaultAsync(cancellationToken);
        return groupId is { } id ? await GetAsync(id, cancellationToken) : null;
    }

    public Task<IntakeSubmissionGroup> GetOrCreateAsync(
        Guid groupId,
        IntakeSourceChannel channel,
        string submissionToken,
        int expectedMemberCount,
        string actor,
        DateTimeOffset receivedAtUtc,
        Guid? parentReceiptId,
        DateTimeOffset? expectedClaimedAtUtc = null, CancellationToken cancellationToken = default) =>
        // Same concurrent-insert window as AddMemberWithRetryAsync below: two
        // requests replaying the same (channel, token) can both read "no
        // existing group" and race the unique (SourceChannel, SubmissionToken)
        // index at commit.
        StoreConcurrencyRetry.ExecuteAsync(
            token => GetOrCreateCoreAsync(
                groupId,
                channel,
                submissionToken,
                expectedMemberCount,
                actor,
                receivedAtUtc,
                parentReceiptId,
                expectedClaimedAtUtc,
                token),
            cancellationToken,
            exception => exception is TimeoutException || StoreConcurrencyRetry.IsDeadlockOrKeyCollision(exception));

    private async Task<IntakeSubmissionGroup> GetOrCreateCoreAsync(
        Guid groupId,
        IntakeSourceChannel channel,
        string submissionToken,
        int expectedMemberCount,
        string actor,
        DateTimeOffset receivedAtUtc,
        Guid? parentReceiptId,
        DateTimeOffset? expectedClaimedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The registration a WhatsApp set's sender typed is the claim's: the
        // group declares it, so its routing reads no plate.
        string? typedRegistration = null;
        if (expectedClaimedAtUtc is { } claimedAt)
        {
            await context.Database.AcquireExclusiveAppLockAsync(transaction, "whatsapp-burst-submission:" + submissionToken,
                "Could not acquire the WhatsApp submission lock.", cancellationToken);
            var claimed = channel == IntakeSourceChannel.WhatsApp
                ? await context.Set<WhatsAppBurstClaimEntity>()
                    .AsNoTracking()
                    .Where(claim => claim.SubmissionToken == submissionToken
                        && claim.State == WhatsAppBurstClaimStates.Pending && claim.ClaimedAtUtc == claimedAt
                        && context.Set<WhatsAppBurstClaimMemberEntity>().Count(member => member.FirstMessageId == claim.FirstMessageId) == expectedMemberCount)
                    .Select(claim => new { claim.TypedRegistration })
                    .FirstOrDefaultAsync(cancellationToken)
                : null;
            if (claimed is null) throw new IntakeSubmissionGroupSupersededException();
            typedRegistration = claimed.TypedRegistration;
        }
        var group = await GetOrAddGroupAsync(
            context,
            groupId,
            channel,
            submissionToken,
            expectedMemberCount,
            actor,
            receivedAtUtc,
            parentReceiptId,
            declaredRegistration: typedRegistration,
            declaredIncidentDate: null,
            cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await MapAsync(context, group, readAtUtc: null, cancellationToken);
    }

    /// <summary>
    /// The group a submission token names, added to the context when there is
    /// none yet; a token already bound to a different expected count or parent
    /// is refused. Saves nothing, so a caller writes the group in its own
    /// transaction: a photo link's batch close writes it with the capture's
    /// settle (<see cref="EfPhotoCaptureStore.CloseBatchAsync"/>).
    /// </summary>
    internal static async Task<IntakeSubmissionGroupEntity> GetOrAddGroupAsync(
        PegasusDbContext context,
        Guid groupId,
        IntakeSourceChannel channel,
        string submissionToken,
        int expectedMemberCount,
        string actor,
        DateTimeOffset receivedAtUtc,
        Guid? parentReceiptId,
        string? declaredRegistration,
        DateOnly? declaredIncidentDate,
        CancellationToken cancellationToken)
    {
        var channelCode = EfIntakeReceiptStore.ToCode(channel);
        var existing = await context.IntakeSubmissionGroups
            .SingleOrDefaultAsync(
                item => item.SourceChannel == channelCode && item.SubmissionToken == submissionToken,
                cancellationToken);
        if (existing is null)
        {
            existing = new()
            {
                Id = groupId,
                SourceChannel = channelCode,
                SubmissionToken = submissionToken,
                ExpectedMemberCount = expectedMemberCount,
                Actor = actor,
                ReceivedAtUtc = receivedAtUtc,
                ParentReceiptId = parentReceiptId,
                DeclaredRegistration = declaredRegistration,
                DeclaredIncidentDate = declaredIncidentDate
            };
            context.IntakeSubmissionGroups.Add(existing);
        }
        else if (existing.ExpectedMemberCount != expectedMemberCount
            || existing.ParentReceiptId != parentReceiptId)
        {
            throw new InvalidDataException(
                "The submission token is already bound to different group provenance.");
        }

        return existing;
    }

    public Task<IntakeSubmissionGroupMember> AddMemberAsync(
        Guid groupId,
        int ordinal,
        ReceivedIntake received,
        CancellationToken cancellationToken = default) =>
        AddMemberWithRetryAsync(groupId, ordinal, received, cancellationToken);

    // Same shape as EfIntakeWorkStore.ReceiveWithRetryAsync: the read-then-
    // insert below can lose a race on the unique (GroupId, Ordinal) index
    // when two requests replay the same submission token concurrently (the
    // same ordinal is deterministic per token, so both can read "no existing
    // member" before either commits). Retrying re-reads first, so the loser
    // of the race sees the winner's row and returns it instead of failing.
    private Task<IntakeSubmissionGroupMember> AddMemberWithRetryAsync(
        Guid groupId,
        int ordinal,
        ReceivedIntake received,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => AddMemberCoreAsync(groupId, ordinal, received, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);

    private async Task<IntakeSubmissionGroupMember> AddMemberCoreAsync(
        Guid groupId,
        int ordinal,
        ReceivedIntake received,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var group = await context.IntakeSubmissionGroups.SingleOrDefaultAsync(
            item => item.Id == groupId,
            cancellationToken)
            ?? throw new InvalidDataException("The submission group was not found.");
        var (member, added) = await AddMemberEntityAsync(
            context, group, ordinal, received.StagedReceiptId, cancellationToken);
        if (!added)
        {
            await transaction.CommitAsync(cancellationToken);
            return await MapMemberAsync(context, member, received.IsDuplicate, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        if (ordinal == group.ExpectedMemberCount - 1 && group.SourceChannel is "manual_upload" or "whatsapp")
        {
            var roster = await (
                from item in context.IntakeSubmissionGroupMembers
                join staged in context.IntakeStagedReceipts on item.StagedReceiptId equals staged.Id
                where item.GroupId == groupId && staged.DeclaredCaseId != null
                orderby item.Ordinal
                select new { staged.Id, staged.DeclaredCaseId, staged.DeclaredDocumentType, staged.MediaType, staged.SourceHash })
                .ToArrayAsync(cancellationToken);
            if (roster.Length == group.ExpectedMemberCount && roster[0].DeclaredCaseId is { } caseId
                && roster.All(item => item.DeclaredCaseId == caseId))
            {
                await EfDocumentCustodyStore.ReserveCaseImagesAsync(context, caseId,
                    roster.Select(item => new CaseImageCandidate($"upload:{item.Id:N}",
                        IntakeCaseEvidenceRoles.ForDeclaredUpload(item.MediaType,
                            EfIntakeReceiptStore.ParseDeclaredDocumentType(item.DeclaredDocumentType)),
                        item.MediaType, item.SourceHash, StagedReceiptId: item.Id)),
                    member.AddedAtUtc, cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return new(groupId, ordinal, member.StagedReceiptId, member.SourceFileName, member.SourceHash, received.IsDuplicate);
    }

    /// <summary>
    /// Adds the staged receipt as the group's member at its ordinal, or finds
    /// it there already (<c>Added</c> false); another receipt at that ordinal,
    /// or a discarded group, is refused. Saves nothing, so a caller writes the
    /// member in its own transaction (<see cref="GetOrAddGroupAsync"/>).
    /// </summary>
    internal static async Task<(IntakeSubmissionGroupMemberEntity Member, bool Added)> AddMemberEntityAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupEntity group,
        int ordinal,
        Guid stagedReceiptId,
        CancellationToken cancellationToken)
    {
        if (group.DiscardedAtUtc is not null)
        {
            throw new InvalidOperationException("The discarded submission cannot accept another file.");
        }
        var staged = await context.IntakeStagedReceipts
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == stagedReceiptId, cancellationToken)
            ?? throw new InvalidDataException("The staged receipt for the group member was not found.");
        var existing = await context.IntakeSubmissionGroupMembers
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.GroupId == group.Id && item.Ordinal == ordinal,
                cancellationToken);
        if (existing is not null)
        {
            if (existing.StagedReceiptId != stagedReceiptId)
            {
                throw new InvalidDataException("The group ordinal is already bound to another receipt.");
            }

            return (existing, false);
        }

        var entity = new IntakeSubmissionGroupMemberEntity
        {
            Id = Guid.NewGuid(),
            GroupId = group.Id,
            Ordinal = ordinal,
            StagedReceiptId = staged.Id,
            SourceFileName = staged.SourceFileName,
            SourceHash = staged.SourceHash,
            AddedAtUtc = DateTimeOffset.UtcNow
        };
        context.IntakeSubmissionGroupMembers.Add(entity);
        group.Version++;
        return (entity, true);
    }

    public async Task<DiscardIntakeSubmissionGroupResult> DiscardAsync(
        DiscardIntakeSubmissionGroupRequest request,
        DateTimeOffset discardedAtUtc,
        CancellationToken cancellationToken = default)
    {
        var operationKey = $"upload-discard:{request.OperationId:N}";
        var fingerprint = DiscardFingerprint(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: the discard is decided on every member receipt's
        // associations, Case links, allocations and Image intakes, and no one
        // row covers them. The settlement lock comes first, as in a group link
        // and a split, which write the same group.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        await context.Database.AcquireExclusiveAppLockAsync(
            transaction,
            EfImageIntakeStore.ManualSettlementLockResource,
            "The submission discard could not be serialized.",
            cancellationToken);

        var group = await context.IntakeSubmissionGroups
            .Include(item => item.Members)
            .SingleOrDefaultAsync(item => item.Id == request.GroupId, cancellationToken);
        if (group is null)
        {
            return DiscardIntakeSubmissionGroupResult.Conflict("This submission is no longer available.");
        }
        if (group.DiscardedAtUtc is not null)
        {
            var replay = string.Equals(group.DiscardOperationKey, operationKey, StringComparison.Ordinal)
                && group.DiscardRequestFingerprint is not null
                && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(group.DiscardRequestFingerprint),
                    Encoding.UTF8.GetBytes(fingerprint));
            return replay
                ? new(true, true, "This submission was already discarded.")
                : DiscardIntakeSubmissionGroupResult.Conflict(
                    "This submission already has a different terminal decision.");
        }
        if (group.SourceChannel != EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload))
        {
            return DiscardIntakeSubmissionGroupResult.Conflict("Only manual uploads can be discarded here.");
        }
        if (group.Version != request.ExpectedGroupVersion)
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission changed after it was reviewed. Refresh and try again.");
        }

        var members = group.Members.OrderBy(item => item.Ordinal).ToArray();
        // The ordinals are unique in the group, and a split leaves gaps in them.
        if (members.Length != group.ExpectedMemberCount)
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission is incomplete. Wait for every file to finish.");
        }

        var stagedReceiptIds = members.Select(item => item.StagedReceiptId).ToArray();
        var workItems = await context.IntakeWorkItems
            .Where(item => stagedReceiptIds.Contains(item.StagedReceiptId))
            .ToArrayAsync(cancellationToken);
        if (workItems.Length != stagedReceiptIds.Length
            || workItems.Any(item => item.State is not ("completed" or "failed")
                || (item.State == "completed" && item.ProcessedReceiptId is null)))
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission is still being processed. Wait for every file to finish.");
        }

        var completedWorkItems = workItems.Where(item => item.State == "completed").ToArray();
        if (completedWorkItems.Length == 0)
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission changed after it was reviewed. Refresh and try again.");
        }

        var receiptIds = completedWorkItems.Select(item => item.ProcessedReceiptId!.Value).Order().ToArray();
        if (receiptIds.Distinct().Count() != receiptIds.Length
            || request.ExpectedReceiptVersions.Count != receiptIds.Length)
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission changed after it was reviewed. Refresh and try again.");
        }
        var receipts = await context.IntakeReceipts
            .Where(item => receiptIds.Contains(item.Id))
            .ToArrayAsync(cancellationToken);
        if (receipts.Length != receiptIds.Length
            || receipts.Any(item => !request.ExpectedReceiptVersions.TryGetValue(item.Id, out var version)
                || item.Version != version))
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "A file in this submission changed after it was reviewed. Refresh and try again.");
        }
        // Check every extant processed receipt across the group (including a
        // failed work item that already wrote a receipt before failing later in
        // processing) so Discard never closes a group whose member already has
        // an active association, Case link, allocation or Image registration.
        var allProcessedReceiptIds = workItems
            .Where(item => item.ProcessedReceiptId is not null)
            .Select(item => item.ProcessedReceiptId!.Value)
            .Distinct()
            .ToArray();
        if (await HasRecordedReceiptDestinationCoreAsync(context, group.Id, allProcessedReceiptIds, cancellationToken)
            || await context.ImageIntakes.AnyAsync(
                item => item.SubmissionGroupId == group.Id,
                cancellationToken))
        {
            return DiscardIntakeSubmissionGroupResult.Conflict(
                "This submission is already associated, allocated, or registered and cannot be discarded.");
        }

        var beforeVersion = group.Version;
        group.Version++;
        group.DiscardedAtUtc = discardedAtUtc;
        group.DiscardedByActorKind = request.Actor.Kind.ToString();
        group.DiscardedByActorSubjectId = request.Actor.SubjectId;
        group.DiscardOperationKey = operationKey;
        group.DiscardRequestFingerprint = fingerprint;
        context.IntakeSubmissionGroupHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            Group = group,
            EventType = "submission_discarded",
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
            OperationKey = operationKey,
            RequestFingerprint = fingerprint,
            OccurredAtUtc = discardedAtUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = group.Version
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(true, false, "This submission was discarded. Its retained source and processing record remain available.");
    }

    public async Task<bool> HasRecordedReceiptDestinationAsync(
        Guid groupId,
        IReadOnlyCollection<Guid> receiptIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receiptIds);
        var distinct = receiptIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinct.Length == 0)
        {
            return false;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await HasRecordedReceiptDestinationCoreAsync(context, groupId, distinct, cancellationToken);
    }

    // Recheck the stored roster inside the same transaction as its links.
    // Only completed originals are in the confirmation. A failed original
    // without a recorded destination stays put and keeps the group open.
    internal static async Task<bool> RequireAttachmentRosterAsync(
        PegasusDbContext context,
        Guid groupId,
        Guid[] receiptIds,
        CancellationToken cancellationToken)
    {
        var group = await context.IntakeSubmissionGroups.AsNoTracking()
            .Include(item => item.Members)
            .SingleOrDefaultAsync(item => item.Id == groupId, cancellationToken);
        if (group is null || group.DiscardedAtUtc is not null
            || group.SourceChannel != EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload)
            || group.Members.Count != group.ExpectedMemberCount)
        {
            throw new IntakeVersionConflictException();
        }

        var members = group.Members.OrderBy(item => item.Ordinal).ToArray();
        var stagedIds = members.Select(item => item.StagedReceiptId).ToArray();
        var work = await context.IntakeWorkItems.AsNoTracking()
            .Where(item => stagedIds.Contains(item.StagedReceiptId))
            .ToDictionaryAsync(item => item.StagedReceiptId, cancellationToken);
        var completed = new List<Guid>();
        var failed = new List<Guid>();
        for (var index = 0; index < members.Length; index++)
        {
            if (!work.TryGetValue(stagedIds[index], out var item))
            {
                throw new IntakeVersionConflictException();
            }
            if (item.State == "completed" && item.ProcessedReceiptId is { } id)
            {
                completed.Add(id);
            }
            else if (item.State == "failed")
            {
                if (item.ProcessedReceiptId is { } failedId)
                {
                    failed.Add(failedId);
                }
            }
            else
            {
                throw new IntakeVersionConflictException();
            }
        }
        if (receiptIds.Length == 0 || receiptIds.Distinct().Count() != receiptIds.Length
            || !completed.SequenceEqual(receiptIds)
            || await HasRecordedReceiptDestinationCoreAsync(context, groupId, failed.ToArray(), cancellationToken))
        {
            throw new IntakeVersionConflictException();
        }

        return members.Length == completed.Count;
    }

    private static async Task<bool> HasRecordedReceiptDestinationCoreAsync(
        PegasusDbContext context,
        Guid groupId,
        Guid[] receiptIds,
        CancellationToken cancellationToken)
    {
        if (receiptIds.Length == 0)
        {
            return false;
        }

        if (await context.IntakeManualAssociations.AnyAsync(
                item => receiptIds.Contains(item.IntakeReceiptId) && item.IsActive,
                cancellationToken)
            || await context.CaseIntakeLinks.AnyAsync(
                item => receiptIds.Contains(item.IntakeReceiptId),
                cancellationToken)
            || await context.IntakeAllocationAttempts.AnyAsync(
                item => receiptIds.Contains(item.IntakeReceiptId) && item.Status == "succeeded",
                cancellationToken)
            || await context.ImageIntakes.AnyAsync(
                item => receiptIds.Contains(item.OriginReceiptId),
                cancellationToken))
        {
            return true;
        }

        // Check actual registered membership of any Image intake on this group
        // (EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync): a non-origin
        // photograph registered into the group's Image intake belongs to that
        // record even if its work item fails on a later pass, whereas a sibling
        // that never joined the record is absent from its registered receipts.
        var groupRegistrations = await context.ImageIntakes.AsNoTracking()
            .Where(item => item.SubmissionGroupId == groupId)
            .Select(item => new { item.OriginReceiptId, item.SubmissionGroupId })
            .ToArrayAsync(cancellationToken);
        foreach (var registration in groupRegistrations)
        {
            var registeredIds = await EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync(
                context,
                registration.OriginReceiptId,
                registration.SubmissionGroupId,
                cancellationToken);
            if (registeredIds.Any(id => receiptIds.Contains(id)))
            {
                return true;
            }
        }

        return false;
    }

    public async Task DeclineImageMatchAsync(
        Guid groupId,
        string staffSubjectId,
        DateTimeOffset declinedAtUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staffSubjectId);
        var operationKey = $"image-match-decline:{groupId:N}";
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var group = await context.IntakeSubmissionGroups
            .SingleOrDefaultAsync(item => item.Id == groupId, cancellationToken);
        if (group is null || group.DiscardedAtUtc is not null || group.ImageMatchDeclinedAtUtc is not null)
        {
            return;
        }

        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{groupId:N}|image_match_declined|{staffSubjectId}")));
        var beforeVersion = group.Version;
        group.Version++;
        group.ImageMatchDeclinedAtUtc = declinedAtUtc;
        group.ImageMatchDeclinedByActorSubjectId = staffSubjectId;
        context.IntakeSubmissionGroupHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            Group = group,
            EventType = "image_match_declined",
            ActorKind = "Staff",
            ActorSubjectId = staffSubjectId,
            ActorRolesJson = "[]",
            OperationKey = operationKey,
            RequestFingerprint = fingerprint,
            OccurredAtUtc = declinedAtUtc,
            BeforeVersion = beforeVersion,
            AfterVersion = group.Version
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(
        Guid groupId,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.IntakeSubmissionGroupMembers
            .AsNoTracking()
            .Where(item => item.GroupId == groupId)
            .OrderBy(item => item.Ordinal)
            .ToArrayAsync(cancellationToken);
        return await MapMembersAsync(context, entities, false, cancellationToken);
    }

    private static async Task<IntakeSubmissionGroup> MapAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupEntity entity,
        DateTimeOffset? readAtUtc,
        CancellationToken cancellationToken)
    {
        var members = await context.IntakeSubmissionGroupMembers
            .AsNoTracking()
            .Where(item => item.GroupId == entity.Id)
            .OrderBy(item => item.Ordinal)
            .ToArrayAsync(cancellationToken);
        var mapped = await MapMembersAsync(context, members, false, cancellationToken);

        return new(
            entity.Id,
            EfIntakeReceiptStore.ParseSourceChannel(entity.SourceChannel),
            entity.SubmissionToken,
            entity.ExpectedMemberCount,
            entity.Actor,
            entity.ReceivedAtUtc,
            mapped,
            entity.ParentReceiptId,
            entity.Version,
            entity.DiscardedAtUtc is null ? null : new(
                entity.DiscardedByActorKind!,
                entity.DiscardedByActorSubjectId!,
                entity.DiscardedAtUtc.Value,
                entity.DiscardOperationKey!,
                entity.DiscardRequestFingerprint!),
            entity.ImageMatchDeclinedAtUtc is null ? null : new(
                entity.ImageMatchDeclinedByActorSubjectId!,
                entity.ImageMatchDeclinedAtUtc.Value))
        {
            ReadAtUtc = readAtUtc,
            DeclaredRegistration = entity.DeclaredRegistration,
            DeclaredIncidentDate = entity.DeclaredIncidentDate
        };
    }

    private static async Task<IntakeSubmissionGroupMember> MapMemberAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupMemberEntity entity,
        bool isDuplicate,
        CancellationToken cancellationToken) =>
        (await MapMembersAsync(context, [entity], isDuplicate, cancellationToken))[0];

    /// <summary>
    /// Maps members with two set reads however many there are: the staged
    /// receipts, then each member's processing outcome. A member whose staged
    /// receipt is missing still throws, and the input order is kept.
    /// </summary>
    private static async Task<List<IntakeSubmissionGroupMember>> MapMembersAsync(
        PegasusDbContext context,
        IntakeSubmissionGroupMemberEntity[] entities,
        bool isDuplicate,
        CancellationToken cancellationToken)
    {
        if (entities.Length == 0)
        {
            return [];
        }

        var stagedIds = entities.Select(entity => entity.StagedReceiptId).Distinct().ToArray();
        var staged = (await context.IntakeStagedReceipts
                .AsNoTracking()
                .Where(item => stagedIds.Contains(item.Id))
                .ToArrayAsync(cancellationToken))
            .ToDictionary(item => item.Id);
        // The member's own read status, from the receipt its processing produced:
        // a file that could not be read is flagged on its row, never split off.
        var outcomes = (await (
                    from work in context.IntakeWorkItems.AsNoTracking()
                    join receipt in context.IntakeReceipts.AsNoTracking() on work.ProcessedReceiptId equals receipt.Id
                    where stagedIds.Contains(work.StagedReceiptId)
                    select new { work.StagedReceiptId, receipt.Id, receipt.Decision })
                .ToArrayAsync(cancellationToken))
            .GroupBy(item => item.StagedReceiptId)
            .ToDictionary(group => group.Key, group => group.First());
        var members = new List<IntakeSubmissionGroupMember>(entities.Length);
        foreach (var entity in entities)
        {
            if (!staged.TryGetValue(entity.StagedReceiptId, out var receipt))
            {
                throw new InvalidOperationException($"Staged receipt {entity.StagedReceiptId} for the group member was not found.");
            }

            outcomes.TryGetValue(entity.StagedReceiptId, out var processed);
            members.Add(new(
                entity.GroupId,
                entity.Ordinal,
                entity.StagedReceiptId,
                receipt.SourceFileName,
                receipt.SourceHash,
                isDuplicate)
            {
                ProcessedReceiptId = processed?.Id,
                CouldNotBeRead = processed is null
                    ? null
                    : IntakeDecisionPolicy.CouldNotBeRead(EfIntakeReceiptStore.ParseDecision(processed.Decision))
            });
        }

        return members;
    }

    private static string DiscardFingerprint(DiscardIntakeSubmissionGroupRequest request)
    {
        var material = string.Join('|',
            request.GroupId.ToString("N"),
            request.ExpectedGroupVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            request.OperationId.ToString("N"),
            request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            string.Join(',', request.ExpectedReceiptVersions
                .OrderBy(item => item.Key)
                .Select(item => $"{item.Key:N}:{item.Value}")));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

}
