using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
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

    /// <summary>How many unsubmitted images one read of the list takes; the oldest first.</summary>
    private const int DefaultPageSize = 600;

    /// <summary>How many unsubmitted images one read of the list takes; a test sets it small.</summary>
    internal int PageSize { get; init; } = DefaultPageSize;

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
                claim.LastAttemptedAtUtc,
                claim.TypedRegistration)
            {
                InheritedPlateRegistration = claim.InheritedPlateRegistration,
                RunUnresolved = claim.RunUnresolved,
                RunKey = claim.RunKey
            })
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
        var activeUploadChatIds = await (
                from observation in context.Set<WhatsAppMediaReaderObservationEntity>().AsNoTracking()
                join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                    on observation.MessageId equals message.Id
                join chat in chats on message.ChatId equals chat.Id
                where observation.FirstSeenUtc > cachedGiveUpBefore
                    && !message.FromMe
                    && !message.IsCollisionEngineersSender
                    && message.RevokedAtUtc == null
                    && (message.MimeType == "image/jpeg" || message.MimeType == "image/png")
                    && message.MessageType != "sticker"
                select message.ChatId)
            .Distinct()
            .ToListAsync(cancellationToken);
        // The list is read in pages by keyset (time, id), each only the
        // metadata of the messages, until it ends. A burst is judged only
        // against the whole list, because a typed registration, an album or a
        // run of one vehicle can reach any distance, so no page edge can cut
        // one and no limit on the pages can stall one. The cost grows with the
        // number of unfiled pictures in wanted chats, which is one page or
        // less when the Worker keeps up.
        var candidates = new List<Candidate>();
        var hasAfter = false;
        var afterTimestamp = DateTimeOffset.MinValue;
        var afterId = Guid.Empty;
        while (true)
        {
            var lastTimestamp = afterTimestamp;
            var lastId = afterId;
            var haveAfter = hasAfter;
            var items = await (
                    from message in context.Set<RetainedWhatsAppMessageEntity>()
                    join chat in chats on message.ChatId equals chat.Id
                    where !message.FromMe
                        && !message.IsCollisionEngineersSender
                        && message.RevokedAtUtc == null
                        && message.MediaBurstKey == null
                        && message.IntakeReceiptId == null
                        && (message.MimeType == "image/jpeg" || message.MimeType == "image/png")
                        && message.MessageType != "sticker"
                        // Cached files stay listed for their message-time hour,
                        // or while a recent upload in their chat may establish a
                        // later send arrival; uncached files retain their five-minute
                        // wait from when Pegasus retained them.
                        && (message.StagedBlobKey != null
                            || message.RetainedAtUtc > retentionGiveUpBefore
                            || (message.IsMediaLocallyCachedOnHost
                                && (message.TimestampUtc > cachedGiveUpBefore
                                    || activeUploadChatIds.Contains(message.ChatId))))
                        && (!haveAfter
                            || message.TimestampUtc > lastTimestamp
                            || (message.TimestampUtc == lastTimestamp && message.Id.CompareTo(lastId) > 0))
                    orderby message.TimestampUtc, message.Id
                    select new Candidate(
                        message.Id,
                        message.ChatId,
                        chat.IsGroup,
                        message.AuthorJid,
                        message.ParentAlbumMessageKey,
                        message.TimestampUtc,
                        message.RowId,
                        message.StagedBlobKey,
                        message.MimeType!,
                        message.FileName,
                        message.PreClaimPlateBlobKey,
                        message.PreClaimPlateSha256,
                        message.PreClaimPlateOutcome,
                        message.PreClaimPlateRegistration,
                        message.PreClaimPlateConfidence,
                        message.PreClaimPlateEngineKey,
                        message.PreClaimPlateEngineVersion,
                        message.PreClaimPlateModelHashes,
                        message.PreClaimPlateFailureCode,
                        message.PreClaimPlateFailureReason,
                        message.StagedBlobSha256,
                        message.RetainedAtUtc,
                        message.IsMediaLocallyCachedOnHost,
                        context.Set<WhatsAppMediaReaderObservationEntity>().AsNoTracking()
                            .Where(observation => observation.MessageId == message.Id)
                            .Select(observation => (DateTimeOffset?)observation.FirstSeenUtc)
                            .Min()))
                .Take(PageSize)
                .AsNoTracking()
                .ToListAsync(cancellationToken);
            candidates.AddRange(items);
            if (items.Count < PageSize)
            {
                break;
            }

            hasAfter = true;
            afterTimestamp = items[^1].TimestampUtc;
            afterId = items[^1].MessageId;
        }

        // First find each send for its wait clocks. Expired missing files are
        // then removed before the normal vehicle split, just as today's listing
        // removes them before grouping.
        candidates = [.. WhatsAppVehicleGrouping.Order(candidates, item => item.TimestampUtc, item => item.RowId, item => item.MessageId)];
        var candidatesById = candidates.ToDictionary(item => item.MessageId);
        var eligibleCandidates = new List<Candidate>();
        var sendIdByMessage = new Dictionary<Guid, Guid>();
        var sendWaits = new Dictionary<Guid, SendWait>();
        var sendPictures = WhatsAppBurstIntake.SendGroups([.. candidates.Select(GroupingPicture)]);
        foreach (var send in sendPictures)
        {
            var sendId = send[0].MessageId;
            var sendCandidates = send.Select(item => candidatesById[item.MessageId]).ToList();
            var firstArrival = sendCandidates.Select(item => item.FirstSeenUtc).Min();
            var newestArrival = sendCandidates.Select(item => item.FirstSeenUtc).Max();
            foreach (var item in sendCandidates)
            {
                var keep = item.StagedBlobKey is not null
                    || item.RetainedAtUtc > retentionGiveUpBefore
                    || (item.IsMediaLocallyCachedOnHost
                        && WhatsAppBurstIntake.FileWaitBaseUtc(item.TimestampUtc, firstArrival)
                            + WhatsAppBurstIntake.FileWait > nowUtc);
                if (!keep)
                {
                    continue;
                }

                eligibleCandidates.Add(item);
                sendIdByMessage.Add(item.MessageId, sendId);
            }

            sendWaits.Add(sendId, new(sendCandidates[^1].TimestampUtc, firstArrival, newestArrival));
        }

        var settled = new List<(List<Candidate> Burst, string? Typed)>();
        eligibleCandidates = [.. WhatsAppVehicleGrouping.Order(eligibleCandidates, item => item.TimestampUtc, item => item.RowId, item => item.MessageId)];
        foreach (var (burst, typed) in await SplitAsync(context, eligibleCandidates, cancellationToken))
        {
            var last = burst[^1].TimestampUtc;
            var sendIds = burst.Select(item => sendIdByMessage[item.MessageId]).Distinct().ToList();
            var quietBase = sendIds
                .Where(sendId => sendWaits[sendId].FirstArrivalUtc is not null)
                .Select(sendId => WhatsAppBurstIntake.QuietBaseUtc(
                    sendWaits[sendId].LastMessageTimestampUtc,
                    sendWaits[sendId].NewestArrivalUtc))
                .Append(last)
                .Max();
            var quiet = quietBase + WhatsAppBurstIntake.Quiet <= nowUtc;
            var waiting = burst.Any(item => item.StagedBlobKey is null);
            if (quiet && !waiting)
            {
                settled.Add((burst, typed));
            }
        }

        var chosen = WhatsAppVehicleGrouping.Order(settled, item => item.Burst[0].TimestampUtc,
                item => item.Burst[0].RowId, item => item.Burst[0].MessageId)
            .Take(maximumBursts)
            .ToList();
        if (chosen.Count == 0)
        {
            return [];
        }

        var facts = await WhatsAppDestinationLinks.ReadAsync(
            context, [.. chosen.SelectMany(item => item.Burst.Select(image => image.MessageId))], cancellationToken);
        IReadOnlyList<Guid> noCases = [];

        // What the chat's linked Cases can confirm of an unsure plate read, for
        // the sets that will be cut by their plates (a staff-linked set, a set
        // with a typed registration and a lone picture are not).
        var linkedRegistrations = new Dictionary<Guid, IReadOnlyList<string>>();
        foreach (var chatId in chosen
            .Where(item => item.Typed is null && item.Burst.Count > 1)
            .Select(item => item.Burst[0].ChatId).Distinct())
        {
            var linkedCases = (
                from message in context.Set<RetainedWhatsAppMessageEntity>()
                where message.ChatId == chatId
                join link in context.Set<WhatsAppMessageCaseLinkEntity>() on message.Id equals link.MessageId
                where link.UnlinkedAtUtc == null && link.LinkedAtUtc <= nowUtc
                    && link.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId
                select link.CaseId).Distinct();
            linkedRegistrations[chatId] =
                await EfImageIntakeSourceReads.LinkedRegistrationsAsync(context, linkedCases, cancellationToken);
        }

        return
        [
            .. chosen.Select(item => new WhatsAppBurst(
                item.Burst[0].MessageId,
                item.Burst[0].ChatId,
                [.. item.Burst.Select(image => new WhatsAppBurstImage(
                    image.MessageId,
                    image.TimestampUtc,
                    image.StagedBlobKey!,
                    image.MimeType,
                    FileNameOf(image))
                {
                    PlateRead = image.PlateRead,
                    RowId = image.RowId,
                    AlbumKey = image.AlbumKey,
                    Sha256 = image.StagedBlobSha256?.Trim().ToLowerInvariant()
                })],
                item.Burst.ToDictionary(
                    image => image.MessageId,
                    image => facts.Linked.GetValueOrDefault(image.MessageId) ?? noCases))
            {
                TypedRegistration = item.Typed,
                StaffLinkedCaseIds = item.Burst.ToDictionary(
                    image => image.MessageId,
                    image => facts.Staff.GetValueOrDefault(image.MessageId) ?? noCases),
                CaseRegistrations = facts.Registrations,
                ChatLinkedRegistrations = linkedRegistrations.GetValueOrDefault(item.Burst[0].ChatId)
            })
        ];
    }

    public async Task<bool> RecordPlateReadAsync(
        Guid messageId, WhatsAppStoredPlateRead read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Only the file the message still holds and no claim has taken, and
        // only when these bytes have no read yet: two passes can read the same
        // picture, and the first read to be kept is the one both go by.
        var kept = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(message => message.Id == messageId
                && message.StagedBlobKey == read.BlobKey
                && message.MediaBurstKey == null
                && (message.PreClaimPlateSha256 == null
                    || message.PreClaimPlateBlobKey != read.BlobKey
                    || message.PreClaimPlateSha256 != read.Sha256))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(message => message.PreClaimPlateBlobKey, read.BlobKey)
                    .SetProperty(message => message.PreClaimPlateSha256, read.Sha256)
                    .SetProperty(message => message.PreClaimPlateOutcome, read.Outcome.ToString())
                    .SetProperty(message => message.PreClaimPlateRegistration, read.Registration)
                    .SetProperty(message => message.PreClaimPlateConfidence, read.Confidence)
                    .SetProperty(message => message.PreClaimPlateEngineKey, read.EngineKey)
                    .SetProperty(message => message.PreClaimPlateEngineVersion, read.EngineVersion)
                    .SetProperty(message => message.PreClaimPlateModelHashes, read.ModelHashes)
                    .SetProperty(message => message.PreClaimPlateFailureCode, read.FailureCode)
                    .SetProperty(message => message.PreClaimPlateFailureReason, read.FailureReason),
                cancellationToken);
        return kept == 1;
    }

    public async Task<IReadOnlySet<string>> FindHeldHashesAsync(
        IReadOnlyCollection<string> sha256s, Guid? declaredCaseId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sha256s);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await HeldHashesAsync(context, sha256s, declaredCaseId, cancellationToken);
    }

    /// <summary>
    /// The hashes among those given that Pegasus holds: a picture of a Case that
    /// is not archived (a version in any custody state but failed, one staff took
    /// off the Case included), or, when no Case is declared, a picture of a Vehicle
    /// images record still awaiting instruction. A hash is compared as it is
    /// stored, never through a function of the column, so the index is used.
    /// </summary>
    private static async Task<HashSet<string>> HeldHashesAsync(
        PegasusDbContext context,
        IReadOnlyCollection<string> sha256s,
        Guid? declaredCaseId,
        CancellationToken cancellationToken)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        string[] hashes =
        [
            .. sha256s.Select(hash => hash.ToLowerInvariant())
                .Concat(sha256s.Select(hash => hash.ToUpperInvariant()))
                .Distinct(StringComparer.Ordinal)
        ];
        if (hashes.Length == 0)
        {
            return held;
        }

        // Candidates by the hash index, then the Case picture lookup the filing
        // paths use decides which of them a Case actually holds (a confirmed
        // copy, or a pending one with its content kept; a picture staff removed
        // still counts). A Case with no workflow row (a Triage Case) is held
        // unless a workflow archived it.
        var failed = DocumentCustodyStatus.Failed;
        var candidates = await (
                from version in context.Set<DocumentVersionEntity>().AsNoTracking()
                where hashes.Contains(version.Sha256) && version.CustodyStatus != failed
                join document in context.Set<CaseDocumentEntity>().AsNoTracking() on version.DocumentId equals document.Id
                where (declaredCaseId == null || document.CaseId == declaredCaseId)
                    && !context.Set<CaseWorkflowEntity>().Any(
                        workflow => workflow.CaseId == document.CaseId && workflow.ArchivedAtUtc != null)
                select new { document.CaseId, version.Sha256 })
            .Distinct()
            .ToListAsync(cancellationToken);
        List<string> onCases = candidates.Count == 0
            ? []
            : (await EfDocumentCustodyStore.HeldImagesAsync(
                    context,
                    [.. candidates
                        .Select(pair => new EfDocumentCustodyStore.HeldImage(pair.CaseId, pair.Sha256.ToLowerInvariant()))
                        .Distinct()],
                    cancellationToken))
                .Select(pair => pair.Sha256)
                .ToList();
        held.UnionWith(onCases.Select(hash => hash.ToLowerInvariant()));
        if (declaredCaseId is not null)
        {
            return held;
        }

        // An open Vehicle images record holds the photographs it actually shows
        // (its origin receipt's and the registered members' of its group, by the
        // selection its page and merge use), never a staged sibling that did not
        // register and never the source hash of an e-mail that carried them. The
        // incoming hashes narrow the candidates through the retained assets first.
        var candidateReceipts = await context.IntakeAssets.AsNoTracking()
            .Where(asset => hashes.Contains(asset.ContentHash))
            .Select(asset => asset.IntakeReceiptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (candidateReceipts.Count == 0)
        {
            return held;
        }

        var awaiting = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.AwaitingInstruction);
        var candidateGroups = await (
                from evaluation in context.IntakeEvaluations.AsNoTracking()
                where candidateReceipts.Contains(evaluation.ProcessedReceiptId)
                join member in context.IntakeSubmissionGroupMembers.AsNoTracking()
                    on evaluation.StagedReceiptId equals member.StagedReceiptId
                select member.GroupId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var records = await context.ImageIntakes.AsNoTracking()
            .Where(record => record.LifecycleState == awaiting
                && (candidateReceipts.Contains(record.OriginReceiptId)
                    || (record.SubmissionGroupId != null
                        && candidateGroups.Contains(record.SubmissionGroupId.Value))))
            .Select(record => new { record.OriginReceiptId, record.SubmissionGroupId })
            .ToListAsync(cancellationToken);
        foreach (var record in records)
        {
            var photographs = await EfImageIntakeStore.ListPhotographsAsync(
                context, record.OriginReceiptId, record.SubmissionGroupId, cancellationToken);
            held.UnionWith(photographs
                .Select(photograph => photograph.Asset.ContentHash.ToLowerInvariant())
                .Where(hash => sha256s.Contains(hash, StringComparer.OrdinalIgnoreCase)));
        }

        return held;
    }

    public async Task<bool> MarkAlreadyHeldAsync(
        WhatsAppAlreadyHeldSet held, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);
        if (held.Pictures.Count == 0)
        {
            throw new ArgumentException("A held set must contain at least one picture.", nameof(held));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable, so the holdings read under the locks cannot change before
        // the commit: a Case archived or a record closed after the check would
        // otherwise leave a mark no point of the transaction justified.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        try
        {
            // Rows are locked in MessageId order as a claim locks them, so two
            // writers never take two of them in opposite orders. Each must still be
            // unmarked, not filed, not revoked and hold the file that was judged.
            foreach (var picture in held.Pictures.OrderBy(item => item.MessageId))
            {
                var id = picture.MessageId;
                var key = picture.StagedBlobKey;
                var updated = await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(item => item.Id == id
                        && item.MediaBurstKey == null
                        && item.IntakeReceiptId == null
                        && item.RevokedAtUtc == null
                        && item.StagedBlobKey == key)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.MediaBurstKey, WhatsAppBurstIntake.AlreadyHeldKey)
                            .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                            .SetProperty(item => item.Version, item => item.Version + 1),
                        cancellationToken);
                if (updated != 1)
                {
                    return false;
                }
            }

            // Under the locks: a link written since the listing changes where the
            // set goes, and a Case archived or a picture removed since changes what
            // is held. Either way the set is judged again on the next pass.
            var ids = held.Pictures.Select(item => item.MessageId).ToList();
            var facts = await WhatsAppDestinationLinks.ReadAsync(context, ids, cancellationToken);
            var destination = WhatsAppVehicleGrouping.DestinationOf(
                held.TypedRegistration, ids, facts.Linked, facts.Staff, facts.Registrations);
            if (destination.DeclaredCaseId != held.DeclaredCaseId)
            {
                return false;
            }

            var stillHeld = await HeldHashesAsync(
                context, [.. held.Pictures.Select(item => item.Sha256)], held.DeclaredCaseId, cancellationToken);
            if (held.Pictures.Any(item => !stillHeld.Contains(item.Sha256.ToLowerInvariant())))
            {
                return false;
            }

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception)
            when (exception.GetBaseException() is SqlException { Number: 2601 or 2627 or 1205 })
        {
            return false;
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627 or 1205)
        {
            return false;
        }
    }

    public async Task<WhatsAppBurstClaim?> ClaimAsync(
        WhatsAppBurstClaim claim,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        (await ClaimAllAsync([claim], nowUtc, cancellationToken)) is [var only] ? only : null;

    public async Task<IReadOnlyList<WhatsAppBurstClaim>?> ClaimAllAsync(
        IReadOnlyList<WhatsAppBurstClaim> claims,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (claims.Count == 0 || claims.Any(claim => claim.Members.Count == 0))
        {
            throw new ArgumentException("A burst claim must contain at least one member.", nameof(claims));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        try
        {
            var made = new List<WhatsAppBurstClaim>(claims.Count);
            foreach (var claim in claims)
            {
                if (await ClaimWithinAsync(context, claim, nowUtc, cancellationToken) is not { } kept)
                {
                    // Leave without committing: no part of the burst is claimed.
                    return null;
                }

                made.Add(kept);
            }

            // The parts of a run cut by size are judged as the one run they
            // were cut from: a link decides a destination only when it stands on
            // every picture of the run, so a link on some of them declares
            // nothing, and links that now cover the whole run that the claims
            // did not freeze leave the burst to be listed again.
            foreach (var run in claims.Where(claim => claim.RunKey is not null).GroupBy(claim => claim.RunKey))
            {
                var first = run.First();
                var runIds = run.SelectMany(claim => claim.Members.Select(member => member.MessageId)).ToList();
                var facts = await WhatsAppDestinationLinks.ReadAsync(context, runIds, cancellationToken);
                var destination = WhatsAppVehicleGrouping.DestinationOf(
                    first.TypedInput ?? first.TypedRegistration, runIds, facts.Linked, facts.Staff, facts.Registrations);
                if (destination.DeclaredCaseId != first.DeclaredCaseId
                    || !string.Equals(destination.TypedRegistration, first.TypedRegistration, StringComparison.Ordinal))
                {
                    return null;
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return made;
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

    private static async Task<WhatsAppBurstClaim?> ClaimWithinAsync(
        PegasusDbContext context,
        WhatsAppBurstClaim claim,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var orderedMembers = claim.Members.OrderBy(member => member.Ordinal).ToList();
        var memberIds = orderedMembers.Select(member => member.MessageId).ToList();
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
            TypedRegistration = claim.TypedRegistration,
            InheritedPlateRegistration = claim.InheritedPlateRegistration,
            RunUnresolved = claim.RunUnresolved,
            RunKey = claim.RunKey,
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

        if (claim.RunKey is not null)
        {
            // Its destination is the whole run's, checked with the other parts.
            return claim with { Members = orderedMembers, ClaimedAtUtc = nowUtc };
        }

        // The messages are locked now, and a link is written under its
        // message's lock. Staff or Automation may have linked every picture
        // to a Case, or ended that link, since the set was listed: its
        // destination is then not the one the claim would freeze. Leave
        // without committing, and the next pass reads the links afresh.
        var facts = await WhatsAppDestinationLinks.ReadAsync(context, memberIds, cancellationToken);
        var destination = WhatsAppVehicleGrouping.DestinationOf(
            claim.TypedInput ?? claim.TypedRegistration,
            memberIds,
            facts.Linked,
            facts.Staff,
            facts.Registrations);
        if (destination.DeclaredCaseId != claim.DeclaredCaseId
            || !string.Equals(destination.TypedRegistration, claim.TypedRegistration, StringComparison.Ordinal))
        {
            return null;
        }

        return claim with { Members = orderedMembers, ClaimedAtUtc = nowUtc };
    }

    public Task<IReadOnlyList<WhatsAppSentMessage>> ClaimChosenAsync(
        ActionActor actor,
        string operationKey,
        Guid chatId,
        IReadOnlyList<Guid> messageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        // A send that loses a deadlock or a key collision to the Worker's own
        // claim of one of these pictures committed nothing. The next attempt
        // reads the messages afresh, so each picture is reported as it stands.
        return StoreConcurrencyRetry.ExecuteAsync(
            token => ClaimChosenOnceAsync(actor, operationKey, chatId, messageIds, nowUtc, token),
            cancellationToken,
            StoreConcurrencyRetry.IsDeadlockOrKeyCollision);
    }

    private async Task<IReadOnlyList<WhatsAppSentMessage>> ClaimChosenOnceAsync(
        ActionActor actor,
        string operationKey,
        Guid chatId,
        IReadOnlyList<Guid> messageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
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
                    StaffChosen = true,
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
                            && (item.MediaBurstKey == null || item.MediaBurstKey == WhatsAppBurstIntake.AlreadyHeldKey)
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
                        "whatsapp_message_sent_to_vehicle_images",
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
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending
                && item.ClaimedAtUtc == expectedClaim.ClaimedAtUtc
                && context.Set<WhatsAppBurstClaimMemberEntity>().Count(member => member.FirstMessageId == item.FirstMessageId) == expectedClaim.Members.Count)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.State, WhatsAppBurstClaimStates.Submitted)
                    .SetProperty(item => item.CompletedAtUtc, nowUtc),
                cancellationToken);
    }

    public async Task<bool> TryCompleteCommittedClaimAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var claim = await context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending
                && item.ClaimedAtUtc == expectedClaim.ClaimedAtUtc
                && context.Set<WhatsAppBurstClaimMemberEntity>().Count(member => member.FirstMessageId == item.FirstMessageId) == expectedClaim.Members.Count)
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
                && item.State == WhatsAppBurstClaimStates.Pending
                && item.ClaimedAtUtc == expectedClaim.ClaimedAtUtc
                && context.Set<WhatsAppBurstClaimMemberEntity>().Count(member => member.FirstMessageId == item.FirstMessageId) == expectedClaim.Members.Count)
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

    public Task<WhatsAppBurstClaimRelease> ReleaseUnheldMembersAsync(
        WhatsAppBurstClaim claim,
        IReadOnlyCollection<Guid> unheldMessageIds,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(unheldMessageIds);
        var unheld = unheldMessageIds.ToHashSet();
        // A release that loses a deadlock or a key collision to a send or a
        // claim committed nothing; the next attempt reads the claim afresh.
        return StoreConcurrencyRetry.ExecuteAsync(
            token => ReleaseUnheldMembersOnceAsync(claim, unheld, nowUtc, token),
            cancellationToken,
            exception => exception is TimeoutException || StoreConcurrencyRetry.IsDeadlockOrKeyCollision(exception));
    }

    private async Task<WhatsAppBurstClaimRelease> ReleaseUnheldMembersOnceAsync(
        WhatsAppBurstClaim claim,
        HashSet<Guid> unheld,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var unchanged = new WhatsAppBurstClaimRelease(false, null);
        var firstMessageId = claim.FirstMessageId;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.AcquireExclusiveAppLockAsync(transaction, "whatsapp-burst-submission:" + claim.SubmissionToken,
            "Could not acquire the WhatsApp submission lock.", cancellationToken);

        // The claim row is held first, so a second pass releasing the same
        // claim waits here and then finds it changed. Leaving without a
        // commit rolls back every write below.
        var held = await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId
                && item.State == WhatsAppBurstClaimStates.Pending)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(item => item.LastAttemptedAtUtc, nowUtc),
                cancellationToken);
        if (held != 1)
        {
            return unchanged;
        }

        var stored = await context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.FirstMessageId == firstMessageId)
            .Select(item => new { item.ChatId, item.SubmissionToken, item.DeclaredCaseId, item.StaffChosen, item.TypedRegistration, item.InheritedPlateRegistration, item.RunUnresolved, item.RunKey, item.ClaimedAtUtc })
            .SingleAsync(cancellationToken);
        var members = await context.Set<WhatsAppBurstClaimMemberEntity>()
            .AsNoTracking()
            .Where(member => member.FirstMessageId == firstMessageId)
            .OrderBy(member => member.Ordinal)
            .ToListAsync(cancellationToken);
        var expected = claim.Members.OrderBy(member => member.Ordinal).ToList();
        var asRead = stored.ClaimedAtUtc == claim.ClaimedAtUtc
            && string.Equals(stored.SubmissionToken, claim.SubmissionToken, StringComparison.Ordinal)
            && members.Count == expected.Count
            && members.Zip(expected).All(pair => pair.First.MessageId == pair.Second.MessageId
                && pair.First.Ordinal == pair.Second.Ordinal
                && string.Equals(pair.First.StagedBlobKey, pair.Second.StagedBlobKey, StringComparison.Ordinal)
                && string.Equals(pair.First.MemberToken, pair.Second.MemberToken, StringComparison.Ordinal));
        if (!asRead || !members.Any(member => unheld.Contains(member.MessageId)))
        {
            return unchanged;
        }

        // A received member fixes the roster, including the window after its
        // receipt was written and before its group-member row was added.
        var channel = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var submissionToken = stored.SubmissionToken;
        var tokens = members.Select(member => member.MemberToken).ToList();
        var group = await context.IntakeSubmissionGroups.AsNoTracking()
            .Where(item => item.SourceChannel == channel && item.SubmissionToken == submissionToken)
            .Select(item => new { item.Id, item.DiscardedAtUtc }).SingleOrDefaultAsync(cancellationToken);
        var begun = await context.IntakeStagedReceipts.AsNoTracking().AnyAsync(
                receipt => receipt.SourceChannel == channel && tokens.Contains(receipt.ExternalReceiptToken), cancellationToken)
            || await context.IntakeReceipts.AsNoTracking().AnyAsync(
                receipt => receipt.SourceChannel == channel && tokens.Contains(receipt.ExternalReceiptToken), cancellationToken);
        if (group is not null)
        {
            var groupId = group.Id;
            begun = begun || group.DiscardedAtUtc != null
                || await context.IntakeSubmissionGroupMembers.AnyAsync(item => item.GroupId == groupId, cancellationToken)
                || await context.IntakeSubmissionGroupHistory.AnyAsync(item => item.GroupId == groupId, cancellationToken)
                || await context.ImageIntakes.AnyAsync(item => item.SubmissionGroupId == groupId, cancellationToken)
                || await context.UnidentifiedItems.AnyAsync(item => item.OriginKind == "SubmissionGroup" && item.OriginId == groupId, cancellationToken);
            if (!begun)
            {
                var deleted = await context.IntakeSubmissionGroups.Where(item => item.Id == groupId
                        && item.DiscardedAtUtc == null
                        && !context.IntakeSubmissionGroupMembers.Any(member => member.GroupId == item.Id))
                    .ExecuteDeleteAsync(cancellationToken);
                if (deleted != 1) return unchanged;
            }
        }
        if (begun) return unchanged;

        // The messages are locked as every writer of their burst key and
        // links locks them, so a send or a link of one stands in order.
        await WhatsAppMessageEligibility.LockAsync(
            context, [.. members.Select(member => member.MessageId)], track: false, cancellationToken);
        var kept = members.Where(member => !unheld.Contains(member.MessageId)).ToList();
        for (var index = 0; index < members.Count; index++)
        {
            var member = members[index];
            var id = member.MessageId;
            var oldToken = member.MemberToken;
            var ordinal = kept.FindIndex(item => item.MessageId == id);
            string? newToken = ordinal < 0 ? null : WhatsAppBurstIntake.MemberToken(kept[0].MessageId, ordinal);
            var updated = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == id
                    && item.MediaBurstKey == oldToken
                    && item.IntakeReceiptId == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.MediaBurstKey, newToken)
                        .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                        .SetProperty(item => item.Version, item => item.Version + 1),
                    cancellationToken);
            if (updated != 1)
            {
                return unchanged;
            }

            if (ordinal < 0)
            {
                // The file this message points at is known to be gone: a
                // pointer left on it would make the automatic route claim
                // the picture again and set it aside as unreadable.
                var frozenKey = member.StagedBlobKey;
                await context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(item => item.Id == id && item.StagedBlobKey == frozenKey)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(item => item.StagedBlobKey, (string?)null)
                            .SetProperty(item => item.StagedBlobSha256, (string?)null),
                        cancellationToken);
            }
        }

        await context.Set<WhatsAppBurstClaimMemberEntity>()
            .Where(member => member.FirstMessageId == firstMessageId)
            .ExecuteDeleteAsync(cancellationToken);
        await context.Set<WhatsAppBurstClaimEntity>()
            .Where(item => item.FirstMessageId == firstMessageId)
            .ExecuteDeleteAsync(cancellationToken);
        if (kept.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(true, null);
        }

        var first = kept[0];
        var remaining = new WhatsAppBurstClaim(
            first.MessageId,
            stored.ChatId,
            WhatsAppBurstIntake.GroupToken(first.MessageId),
            stored.DeclaredCaseId,
            first.TimestampUtc,
            [
                .. kept.Select((member, ordinal) => new WhatsAppBurstClaimMember(
                    member.MessageId,
                    ordinal,
                    WhatsAppBurstIntake.MemberToken(first.MessageId, ordinal),
                    member.TimestampUtc,
                    member.StagedBlobKey,
                    member.MimeType,
                    member.FileName))
            ],
            stored.ClaimedAtUtc,
            nowUtc,
            stored.TypedRegistration)
        {
            InheritedPlateRegistration = stored.InheritedPlateRegistration,
            RunUnresolved = stored.RunUnresolved,
            RunKey = stored.RunKey
        };
        context.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
        {
            FirstMessageId = remaining.FirstMessageId,
            ChatId = remaining.ChatId,
            SubmissionToken = remaining.SubmissionToken,
            DeclaredCaseId = remaining.DeclaredCaseId,
            TypedRegistration = remaining.TypedRegistration,
            InheritedPlateRegistration = remaining.InheritedPlateRegistration,
            RunUnresolved = remaining.RunUnresolved,
            RunKey = remaining.RunKey,
            StaffChosen = stored.StaffChosen,
            FirstTimestampUtc = remaining.FirstTimestampUtc,
            State = WhatsAppBurstClaimStates.Pending,
            ClaimedAtUtc = remaining.ClaimedAtUtc,
            LastAttemptedAtUtc = nowUtc
        });
        foreach (var member in remaining.Members)
        {
            context.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
            {
                MessageId = member.MessageId,
                FirstMessageId = remaining.FirstMessageId,
                Ordinal = member.Ordinal,
                MemberToken = member.MemberToken,
                TimestampUtc = member.TimestampUtc,
                StagedBlobKey = member.StagedBlobKey,
                MimeType = member.MimeType,
                FileName = member.FileName
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(true, remaining);
    }

    public async Task AbandonClaimAsSkippedAsync(
        Guid firstMessageId,
        DateTimeOffset nowUtc,
        WhatsAppBurstClaim expectedClaim, CancellationToken cancellationToken)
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
                && item.State == WhatsAppBurstClaimStates.Pending
                && item.ClaimedAtUtc == expectedClaim.ClaimedAtUtc
                && context.Set<WhatsAppBurstClaimMemberEntity>().Count(member => member.FirstMessageId == item.FirstMessageId) == expectedClaim.Members.Count)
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
    /// Unsubmitted images in time order, cut into sets by
    /// <see cref="WhatsAppVehicleGrouping"/>: the registration each sender
    /// typed nearest to a picture groups it, and pictures with none typed keep
    /// the old rule, one sender's images in one chat with no gap longer than
    /// <see cref="WhatsAppBurstIntake.Gap"/> or of one album, however many.
    /// A group's image with no author starts its own set: anyone may have sent it.
    /// </summary>
    private static async Task<List<(List<Candidate> Burst, string? Typed)>> SplitAsync(
        PegasusDbContext context, List<Candidate> images, CancellationToken cancellationToken)
    {
        if (images.Count == 0)
        {
            return [];
        }

        var typedMessages = await EfWhatsAppTypedRegistrations.ReadAsync(
            context,
            [.. images.Select(image => image.ChatId).Distinct()],
            images.Min(image => image.TimestampUtc),
            images.Max(image => image.TimestampUtc),
            cancellationToken);
        var byId = images.ToDictionary(image => image.MessageId);
        var sets = WhatsAppVehicleGrouping.Split(
            [.. images.Select(GroupingPicture)],
            typedMessages);
        return
        [
            .. sets.Select(set => (
                Burst: set.Pictures.Select(picture => byId[picture.MessageId]).ToList(),
                Typed: set.TypedRegistration))
        ];
    }

    private static string FileNameOf(Candidate item) =>
        FileNameOf(item.FileName, item.MimeType, item.TimestampUtc, item.MessageId);

    private static WhatsAppGroupingPicture GroupingPicture(Candidate image) => new(
        image.MessageId,
        image.ChatId,
        EfWhatsAppTypedRegistrations.SenderKey(image.IsGroup, image.AuthorJid, image.MessageId),
        image.AlbumKey,
        image.TimestampUtc) { RowId = image.RowId };

    private sealed record SendWait(
        DateTimeOffset LastMessageTimestampUtc,
        DateTimeOffset? FirstArrivalUtc,
        DateTimeOffset? NewestArrivalUtc);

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
        long? RowId,
        string? StagedBlobKey,
        string MimeType,
        string? FileName,
        string? PlateBlobKey,
        string? PlateSha256,
        string? PlateOutcome,
        string? PlateRegistration,
        double? PlateConfidence,
        string? PlateEngineKey,
        string? PlateEngineVersion,
        string? PlateModelHashes,
        string? PlateFailureCode,
        string? PlateFailureReason,
        string? StagedBlobSha256,
        DateTimeOffset RetainedAtUtc,
        bool IsMediaLocallyCachedOnHost,
        DateTimeOffset? FirstSeenUtc)
    {
        /// <summary>The read taken before claim, when it is of the file the message holds now.</summary>
        public WhatsAppStoredPlateRead? PlateRead =>
            PlateBlobKey is not null
            && PlateSha256 is not null
            && string.Equals(PlateBlobKey, StagedBlobKey, StringComparison.Ordinal)
            && Enum.TryParse<VrmRecognitionOutcomeKind>(PlateOutcome, out var outcome)
                ? new WhatsAppStoredPlateRead(
                    PlateBlobKey,
                    PlateSha256,
                    outcome,
                    PlateRegistration,
                    PlateConfidence,
                    PlateEngineKey ?? string.Empty,
                    PlateEngineVersion ?? string.Empty,
                    PlateModelHashes ?? string.Empty,
                    PlateFailureCode,
                    PlateFailureReason)
                : null;
    }
}
