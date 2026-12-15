using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Finds the images a chat whose files Pegasus wants has sent together, once
/// they are quiet, and keeps on each message what its image was submitted
/// under. The submission itself is Core's.
/// </summary>
internal sealed class EfWhatsAppBurstStore(IDbContextFactory<PegasusDbContext> contextFactory)
    : IWhatsAppBurstStore, IWhatsAppChosenBurstStore
{
    private const string ChosenMessageAggregate = "whatsapp_message";
    private const string ChosenPolicyVersion = "whatsapp-chosen-intake/v1";

    private sealed record ChosenIntake(string MediaBurstKey, string SubmissionToken);

    /// <summary>How many unsubmitted images one pass reads; the oldest first.</summary>
    private const int CandidateLimit = 600;

    public async Task<IReadOnlyList<WhatsAppBurstClaim>> ListPendingClaimsAsync(
        int maximumClaims,
        WhatsAppBurstClaimPosition? after,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumClaims);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.State == WhatsAppBurstClaimStates.Pending);
        if (after is not null)
        {
            var afterClaimed = after.ClaimedAtUtc;
            var afterId = after.FirstMessageId;
            if (after.LastAttemptedAtUtc is { } afterAttempted)
            {
                query = query.Where(item => item.LastAttemptedAtUtc != null
                    && (item.LastAttemptedAtUtc > afterAttempted
                        || (item.LastAttemptedAtUtc == afterAttempted
                            && (item.ClaimedAtUtc > afterClaimed
                                || (item.ClaimedAtUtc == afterClaimed
                                    && item.FirstMessageId.CompareTo(afterId) > 0)))));
            }
            else
            {
                query = query.Where(item => item.LastAttemptedAtUtc != null
                    || item.ClaimedAtUtc > afterClaimed
                    || (item.ClaimedAtUtc == afterClaimed
                        && item.FirstMessageId.CompareTo(afterId) > 0));
            }
        }

        var claims = await query
            .OrderBy(item => item.LastAttemptedAtUtc)
            .ThenBy(item => item.ClaimedAtUtc)
            .ThenBy(item => item.FirstMessageId)
            .Take(maximumClaims)
            .ToListAsync(cancellationToken);
        if (claims.Count == 0)
        {
            return [];
        }

        var firstIds = claims.Select(item => item.FirstMessageId).ToList();
        var membersByClaim = (await context.Set<WhatsAppBurstClaimMemberEntity>()
                .AsNoTracking()
                .Where(member => firstIds.Contains(member.FirstMessageId))
                .OrderBy(member => member.FirstMessageId)
                .ThenBy(member => member.Ordinal)
                .ToListAsync(cancellationToken))
            .ToLookup(member => member.FirstMessageId);
        return
        [
            .. claims.Select(claim => new WhatsAppBurstClaim(
                claim.FirstMessageId,
                claim.ChatId,
                claim.SubmissionToken,
                claim.DeclaredCaseId,
                claim.FirstTimestampUtc,
                [
                    .. membersByClaim[claim.FirstMessageId]
                        .OrderBy(member => member.Ordinal)
                        .Select(member => new WhatsAppBurstClaimMember(
                            member.MessageId,
                            member.Ordinal,
                            member.MemberToken,
                            member.TimestampUtc,
                            member.StagedBlobKey,
                            member.MimeType,
                            member.FileName))
                ],
                claim.ClaimedAtUtc,
                claim.LastAttemptedAtUtc))
        ];
    }

    public async Task<IReadOnlyList<WhatsAppBurst>> ListSettledAsync(
        DateTimeOffset nowUtc,
        int maximumBursts,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBursts);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var chats = EfWhatsAppStore.EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages);
        var cachedGiveUpBefore = nowUtc - WhatsAppBurstIntake.FileWait;
        var retentionGiveUpBefore = nowUtc - WhatsAppBurstIntake.UncachedFileWait;
        var candidates = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join chat in chats on message.ChatId equals chat.Id
                where !message.FromMe
                    && !message.IsCollisionEngineersSender
                    && message.RevokedAtUtc == null
                    && message.MediaBurstKey == null
                    && message.IntakeReceiptId == null
                    && (message.MimeType == "image/jpeg" || message.MimeType == "image/png")
                    && message.MessageType != "sticker"
                    // An unstaged file waits up to an hour from the message's time
                    // when the office PC has it cached, and never less than five
                    // minutes from when Pegasus retained it, before settling without it.
                    && (message.StagedBlobKey != null
                        || message.RetainedAtUtc > retentionGiveUpBefore
                        || (message.IsMediaLocallyCachedOnHost && message.TimestampUtc > cachedGiveUpBefore))
                orderby message.TimestampUtc, message.Id
                select new Candidate(
                    message.Id,
                    message.ChatId,
                    chat.IsGroup,
                    message.AuthorJid,
                    message.ParentAlbumMessageKey,
                    message.TimestampUtc,
                    message.StagedBlobKey,
                    message.MimeType!,
                    message.FileName))
            .Take(CandidateLimit)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // A read that stopped at its limit may have stopped inside a burst:
        // bursts that reach its end wait for the next pass.
        var readEnd = candidates.Count == CandidateLimit
            ? candidates[^1].TimestampUtc - WhatsAppBurstIntake.Gap
            : DateTimeOffset.MaxValue;
        var settled = new List<List<Candidate>>();
        foreach (var burst in Split(candidates))
        {
            var last = burst[^1].TimestampUtc;
            var quiet = last + WhatsAppBurstIntake.Quiet <= nowUtc;
            var waiting = burst.Any(item => item.StagedBlobKey is null);
            if (quiet && !waiting && last < readEnd)
            {
                settled.Add(burst);
            }
        }

        var chosen = settled
            .OrderBy(burst => burst[0].TimestampUtc)
            .ThenBy(burst => burst[0].MessageId)
            .Take(maximumBursts)
            .ToList();
        if (chosen.Count == 0)
        {
            return [];
        }

        var ids = chosen.SelectMany(burst => burst.Select(item => item.MessageId)).ToList();
        var links = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => new { link.MessageId, link.CaseId })
                .ToListAsync(cancellationToken))
            .ToLookup(link => link.MessageId, link => link.CaseId);
        return
        [
            .. chosen.Select(burst => new WhatsAppBurst(
                burst[0].MessageId,
                burst[0].ChatId,
                [.. burst.Select(item => new WhatsAppBurstImage(
                    item.MessageId,
                    item.TimestampUtc,
                    item.StagedBlobKey!,
                    item.MimeType,
                    FileNameOf(item)))],
                burst.ToDictionary(
                    item => item.MessageId,
                    item => (IReadOnlyList<Guid>)[.. links[item.MessageId].Distinct()])))
        ];
    }

    public async Task<WhatsAppBurstClaim?> ClaimAsync(
        WhatsAppBurstClaim claim,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.Members.Count == 0)
        {
            throw new ArgumentException("A burst claim must contain at least one member.", nameof(claim));
        }

        var orderedMembers = claim.Members.OrderBy(member => member.Ordinal).ToList();
        var memberIds = orderedMembers.Select(member => member.MessageId).ToList();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        try
        {
            var eligibleCount = await context.Set<RetainedWhatsAppMessageEntity>()
                .AsNoTracking()
                .CountAsync(
                    message => memberIds.Contains(message.Id)
                        && message.MediaBurstKey == null
                        && message.IntakeReceiptId == null
                        && message.RevokedAtUtc == null,
                    cancellationToken);
            if (eligibleCount != orderedMembers.Count)
            {
                return null;
            }

            context.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
            {
                FirstMessageId = claim.FirstMessageId,
                ChatId = claim.ChatId,
                SubmissionToken = claim.SubmissionToken,
                DeclaredCaseId = claim.DeclaredCaseId,
                FirstTimestampUtc = claim.FirstTimestampUtc,
                State = WhatsAppBurstClaimStates.Pending,
                ClaimedAtUtc = nowUtc
            });
            foreach (var member in orderedMembers.OrderBy(item => item.MessageId))
            {
                context.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
                {
                    MessageId = member.MessageId,
                    FirstMessageId = claim.FirstMessageId,
                    Ordinal = member.Ordinal,
                    MemberToken = member.MemberToken,
                    TimestampUtc = member.TimestampUtc,
                    StagedBlobKey = member.StagedBlobKey,
                    MimeType = member.MimeType,
                    FileName = member.FileName
                });
            }

            await context.SaveChangesAsync(cancellationToken);

            // Lock message rows in canonical MessageId order so overlapping
            // concurrent claims never deadlock on opposite row lock order. The
            // frozen key must still be current when this row is locked: a stale
            // listing cannot create a reference after that key was restaged.
            foreach (var member in orderedMembers.OrderBy(item => item.MessageId))
            {
                var token = member.MemberToken;
                var updated = await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(item => item.Id == member.MessageId
                        && item.MediaBurstKey == null
                        && item.IntakeReceiptId == null
                        && item.RevokedAtUtc == null
                        && item.StagedBlobKey == member.StagedBlobKey)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.MediaBurstKey, token)
                            .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                            .SetProperty(item => item.Version, item => item.Version + 1),
                        cancellationToken);
                if (updated != 1)
                {
                    return null;
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return claim with { Members = orderedMembers };
        }
        catch (DbUpdateException exception)
            when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 or 1205 })
        {
            return null;
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627 or 1205)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<WhatsAppSentMessage>> ClaimChosenAsync(
        ActionActor actor,
        string operationKey,
        Guid chatId,
        IReadOnlyList<Guid> messageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var wanted = messageIds.ToList();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The rows are locked as every writer of a message's links and decision
        // locks them, so a link and a send on one message stand in order.
        var messages = await WhatsAppMessageEligibility.LockAsync(context, wanted, track: false, cancellationToken);
        var linked = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AsNoTracking()
                .Where(link => wanted.Contains(link.MessageId) && link.UnlinkedAtUtc == null)
                .Select(link => link.MessageId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var outcomes = new Dictionary<Guid, WhatsAppSentMessage>();
        var sent = new List<(RetainedWhatsAppMessageEntity Message, WhatsAppChosenMessage Facts)>();
        foreach (var id in messageIds)
        {
            if (!messages.TryGetValue(id, out var message) || message.ChatId != chatId)
            {
                outcomes[id] = new(id, WhatsAppSendOutcome.NotFound);
                continue;
            }

            var facts = new WhatsAppChosenMessage(
                message.Id,
                message.TimestampUtc,
                message.FromMe,
                message.IsCollisionEngineersSender,
                message.RevokedAtUtc is not null,
                message.MediaBurstKey,
                message.IntakeReceiptId,
                linked.Contains(id),
                message.MimeType,
                message.MessageType,
                message.StagedBlobKey,
                message.FileHash,
                message.IsMediaLocallyCachedOnHost,
                message.FileSize);
            if (WhatsAppChosenImages.Classify(facts) is { } refused)
            {
                outcomes[id] = new(id, refused);
                continue;
            }

            sent.Add((message, facts));
        }

        if (sent.Count > 0)
        {
            var byId = sent.ToDictionary(item => item.Facts.Id);
            var sets = WhatsAppChosenImages.Sets(sent.Select(item => item.Facts));
            try
            {
                var set = 0;
                foreach (var members in sets)
                {
                    set++;
                    var first = members[0];
                    var claim = new WhatsAppBurstClaimEntity
                    {
                        FirstMessageId = first.Id,
                        ChatId = chatId,
                        SubmissionToken = WhatsAppBurstIntake.GroupToken(first.Id),
                        DeclaredCaseId = null,
                        FirstTimestampUtc = first.TimestampUtc,
                        State = WhatsAppBurstClaimStates.Pending,
                        ClaimedAtUtc = nowUtc
                    };
                    context.Set<WhatsAppBurstClaimEntity>().Add(claim);
                    var tokens = new Dictionary<Guid, string>();
                    for (var ordinal = 0; ordinal < members.Count; ordinal++)
                    {
                        var facts = members[ordinal];
                        var message = byId[facts.Id].Message;
                        var token = WhatsAppBurstIntake.MemberToken(first.Id, ordinal);
                        tokens[facts.Id] = token;
                        context.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
                        {
                            MessageId = facts.Id,
                            FirstMessageId = first.Id,
                            Ordinal = ordinal,
                            MemberToken = token,
                            TimestampUtc = facts.TimestampUtc,
                            StagedBlobKey = WhatsAppChosenImages.FileKey(facts)!,
                            MimeType = facts.MimeType!,
                            FileName = FileNameOf(message.FileName, facts.MimeType!, facts.TimestampUtc, facts.Id)
                        });
                    }

                    await context.SaveChangesAsync(cancellationToken);
                    foreach (var facts in members.OrderBy(item => item.Id))
                    {
                        var token = tokens[facts.Id];
                        var id = facts.Id;
                        var updated = await context.Set<RetainedWhatsAppMessageEntity>()
                            .Where(item => item.Id == id
                                && item.MediaBurstKey == null
                                && item.IntakeReceiptId == null
                                && item.RevokedAtUtc == null)
                            .ExecuteUpdateAsync(
                                setters => setters
                                    .SetProperty(item => item.MediaBurstKey, token)
                                    .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                                    .SetProperty(item => item.Version, item => item.Version + 1),
                                cancellationToken);
                        if (updated != 1)
                        {
                            return ChangedUnderneath(messageIds, outcomes, sent);
                        }

                        // The staff act is on record as a mark is: one history entry
                        // for each message, naming who and when.
                        EfOrganizationAdministration.AddHistory(
                            context,
                            ChosenMessageAggregate,
                            id,
                            "whatsapp_message_sent_to_image_intake",
                            actor,
                            operationKey,
                            nowUtc,
                            null,
                            null,
                            new ChosenIntake(token, claim.SubmissionToken),
                            ChosenPolicyVersion);
                        outcomes[id] = new(id, WhatsAppSendOutcome.Sent, set);
                    }
                }

                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (DbUpdateException exception)
                when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 or 1205 })
            {
                return ChangedUnderneath(messageIds, outcomes, sent);
            }
            catch (SqlException exception) when (exception.Number is 2601 or 2627 or 1205)
            {
                return ChangedUnderneath(messageIds, outcomes, sent);
            }
        }

        return [.. messageIds.Select(id => outcomes[id])];
    }

    /// <summary>
    /// A picture another writer claimed or filed first is already in Image
    /// Intake; nothing of this attempt was committed.
    /// </summary>
    private static List<WhatsAppSentMessage> ChangedUnderneath(
        IReadOnlyList<Guid> messageIds,
        Dictionary<Guid, WhatsAppSentMessage> outcomes,
        List<(RetainedWhatsAppMessageEntity Message, WhatsAppChosenMessage Facts)> sent)
    {
        foreach (var item in sent)
        {
            outcomes[item.Facts.Id] = new(item.Facts.Id, WhatsAppSendOutcome.AlreadyInImageIntake);
        }

        return [.. messageIds.Select(id => outcomes[id])];
    }

    public async Task CompleteClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, WhatsAppBurstClaimStates.Submitted)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken);
    }

    public async Task<bool> TryCompleteCommittedClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var claim = await context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .Select(item => new { item.FirstMessageId, item.SubmissionToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (claim is null)
        {
            return false;
        }

        var members = await context.Set<WhatsAppBurstClaimMemberEntity>()
            .AsNoTracking()
            .Where(member => member.FirstMessageId == firstMessageId)
            .Select(member => new { member.Ordinal, member.MemberToken })
            .ToListAsync(cancellationToken);
        if (members.Count == 0)
        {
            return false;
        }

        var channel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var group = await context.IntakeSubmissionGroups
            .AsNoTracking()
            .Where(item => item.SourceChannel == channel && item.SubmissionToken == claim.SubmissionToken)
            .Select(item => new { item.Id, item.ExpectedMemberCount })
            .SingleOrDefaultAsync(cancellationToken);
        if (group is null || group.ExpectedMemberCount != members.Count)
        {
            return false;
        }

        var committedOrdinals = await context.IntakeSubmissionGroupMembers
            .AsNoTracking()
            .Where(item => item.GroupId == group.Id)
            .Select(item => item.Ordinal)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (committedOrdinals.Count != members.Count
            || !members.All(member => committedOrdinals.Contains(member.Ordinal)))
        {
            return false;
        }

        var tokens = members.Select(member => member.MemberToken).ToList();
        var stagedCount = await context.IntakeStagedReceipts
            .AsNoTracking()
            .CountAsync(
                receipt => receipt.SourceChannel == channel && tokens.Contains(receipt.ExternalReceiptToken),
                cancellationToken);
        if (stagedCount != members.Count)
        {
            return false;
        }

        var updated = await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, WhatsAppBurstClaimStates.Submitted)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken);
        return updated == 1;
    }

    public async Task DeferPendingClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.LastAttemptedAtUtc, nowUtc),
                cancellationToken);
    }

    public async Task AbandonClaimAsSkippedAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var members = await context.Set<WhatsAppBurstClaimMemberEntity>()
            .AsNoTracking()
            .Where(member => member.FirstMessageId == firstMessageId)
            .Select(member => new { member.MessageId, member.MemberToken })
            .ToListAsync(cancellationToken);
        var abandoned = await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, WhatsAppBurstClaimStates.Skipped)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken);
        if (abandoned == 0)
        {
            return;
        }

        // Preserve any member token that already has a durable staged or
        // processed intake receipt so LinkReceiptsAsync can still attach it.
        var channel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        foreach (var member in members)
        {
            var expectedToken = member.MemberToken;
            var hasDurableReceipt = await context.IntakeStagedReceipts
                    .AsNoTracking()
                    .AnyAsync(
                        receipt => receipt.SourceChannel == channel
                            && receipt.ExternalReceiptToken == expectedToken,
                        cancellationToken)
                || await context.IntakeReceipts
                    .AsNoTracking()
                    .AnyAsync(
                        receipt => receipt.SourceChannel == channel
                            && receipt.ExternalReceiptToken == expectedToken,
                        cancellationToken);
            if (hasDurableReceipt)
            {
                continue;
            }

            await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == member.MessageId
                    && item.IntakeReceiptId == null
                    && item.MediaBurstKey == expectedToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.MediaBurstKey, WhatsAppBurstIntake.SkippedKey)
                        .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                        .SetProperty(item => item.Version, item => item.Version + 1),
                    cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkSubmittedAsync(
        IReadOnlyList<WhatsAppBurstMember> members,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var member in members)
        {
            var token = member.MemberToken;
            await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == member.MessageId && item.MediaBurstKey == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.MediaBurstKey, token)
                        .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                        .SetProperty(item => item.Version, item => item.Version + 1),
                    cancellationToken);
        }
    }

    public async Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var channel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var found = await (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                join receipt in context.IntakeReceipts on message.MediaBurstKey equals receipt.ExternalReceiptToken
                where message.MediaBurstKey != null
                    && message.IntakeReceiptId == null
                    && receipt.SourceChannel == channel
                orderby message.TimestampUtc
                select new { message.Id, ReceiptId = receipt.Id })
            .Take(maximum)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var set = 0;
        foreach (var item in found)
        {
            var receiptId = item.ReceiptId;
            set += await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(message => message.Id == item.Id && message.IntakeReceiptId == null)
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(message => message.IntakeReceiptId, receiptId),
                    cancellationToken);
        }

        return set;
    }

    /// <summary>
    /// Unsubmitted images in time order, cut into bursts: one sender's images
    /// in one chat with no gap longer than <see cref="WhatsAppBurstIntake.Gap"/>,
    /// or of one album, at most
    /// <see cref="IntakeEnvelopeLimits.MaximumWhatsAppBurstFileCount"/> to a burst. A
    /// group's image with no author starts its own burst: anyone may have sent it.
    /// </summary>
    private static List<List<Candidate>> Split(List<Candidate> images)
    {
        var bursts = new List<List<Candidate>>();
        var open = new Dictionary<(Guid ChatId, string Sender), List<Candidate>>();
        foreach (var image in images)
        {
            var sender = image.IsGroup && image.AuthorJid is null
                ? "message:" + image.MessageId.ToString("N")
                : "author:" + image.AuthorJid;
            var joins = open.TryGetValue((image.ChatId, sender), out var current)
                && current.Count < IntakeEnvelopeLimits.MaximumWhatsAppBurstFileCount
                && (image.TimestampUtc - current[^1].TimestampUtc <= WhatsAppBurstIntake.Gap
                    || (image.AlbumKey is not null && image.AlbumKey == current[^1].AlbumKey));
            if (joins)
            {
                current!.Add(image);
            }
            else
            {
                var started = new List<Candidate> { image };
                open[(image.ChatId, sender)] = started;
                bursts.Add(started);
            }
        }

        return bursts;
    }

    private static string FileNameOf(Candidate item) =>
        FileNameOf(item.FileName, item.MimeType, item.TimestampUtc, item.MessageId);

    private static string FileNameOf(string? fileName, string mimeType, DateTimeOffset timestampUtc, Guid messageId)
    {
        if (WhatsAppFileNames.Usable(fileName) is { } given)
        {
            return given;
        }

        var extension = string.Equals(mimeType, "image/png", StringComparison.Ordinal) ? ".png" : ".jpg";
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"whatsapp-{timestampUtc.UtcDateTime:yyyyMMdd-HHmmss}-{messageId.ToString("N")[..8]}{extension}");
    }

    private sealed record Candidate(
        Guid MessageId,
        Guid ChatId,
        bool IsGroup,
        string? AuthorJid,
        string? AlbumKey,
        DateTimeOffset TimestampUtc,
        string? StagedBlobKey,
        string MimeType,
        string? FileName);
}
