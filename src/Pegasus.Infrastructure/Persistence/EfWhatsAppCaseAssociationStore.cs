using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// WhatsApp messages' links to Cases. A link that ends stays as a row, so a
/// message staff unlinked is never linked again by the sweep. The sweep's
/// reads and the staff writes mirror the mail association: a Case takes a
/// link while it has an open workflow or is a Triage Case.
/// </summary>
internal sealed class EfWhatsAppCaseAssociationStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppCaseAssociationStore
{
    internal const string SystemActorId = WhatsAppCaseAssociationPolicy.SystemActorId;
    private const string DefaultManualReason = "staff";
    private const string PolicyVersion = "whatsapp-case-association/v5";
    private static readonly ActionActor SystemActor = ActionActor.SystemWorker(SystemActorId);

    // A receipt keeps each skipped message's outcome as the word the tool answers.
    private static readonly JsonSerializerOptions ReceiptJson = new()
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    // A mark still excludes ordinary association. It cannot exclude a message
    // from a completed merge's correspondence, so both passes see it first.
    private static IQueryable<RetainedWhatsAppMessageEntity> NeverLinked(PegasusDbContext context) =>
        context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .Where(message => message.RevokedAtUtc == null
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == message.Id));

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
        WhatsAppAssociationPosition? after,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var hasAfter = after is not null;
        var afterAt = after?.TimestampUtc ?? DateTimeOffset.MinValue;
        var afterId = after?.MessageId ?? Guid.Empty;
        return await NeverLinked(context)
            .Where(message => !hasAfter
                    || message.TimestampUtc > afterAt
                    || (message.TimestampUtc == afterAt && message.Id.CompareTo(afterId) > 0))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Take(maximum)
            .Select(message => new WhatsAppAssociationPosition(message.TimestampUtc, message.Id,
                message.TriageDisposition != EfWhatsAppStore.UndecidedDisposition, message.ChatId))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
        DateTimeOffset? sinceUtc,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = NeverLinked(context);
        if (sinceUtc is { } since)
        {
            query = query.Where(message => message.RetainedAtUtc >= since);
        }

        return await query
            .OrderByDescending(message => message.RetainedAtUtc)
            .ThenByDescending(message => message.TimestampUtc)
            .ThenByDescending(message => message.Id)
            .Take(maximum)
            .Select(message => new WhatsAppAssociationPosition(message.TimestampUtc, message.Id,
                message.TriageDisposition != EfWhatsAppStore.UndecidedDisposition, message.ChatId))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The sweep has just checked the whole page against completed merges.
        return await ReadEvidenceWithAsync(context, messageId, cancellationToken, checkMerge: false);
    }

    /// <summary>
    /// The signals for one message, read in the caller's context so that a
    /// write holding the message can ask what the rule would do with it now.
    /// </summary>
    internal static async Task<WhatsAppAssociationEvidence?> ReadEvidenceWithAsync(
        PegasusDbContext context,
        Guid messageId,
        CancellationToken cancellationToken,
        bool checkMerge = true)
    {
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.Id == messageId
                && item.RevokedAtUtc == null
                && item.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == item.Id))
            .Select(item => new
            {
                item.Id,
                item.ChatId,
                item.TimestampUtc,
                item.QuotedStanzaId,
                item.Body,
                item.Caption,
                item.FileName,
                item.IntakeReceiptId,
                item.MessageType,
                item.MimeType
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
        }

        if (checkMerge)
        {
            // A guarded staff/Automation command asks the same question while
            // holding this message. There was no preceding sweep page for it.
            var windows = await CompletedWindowsAsync(context,
                context.Set<RetainedWhatsAppMessageEntity>().Where(row => row.Id == messageId),
                message.TimestampUtc, cancellationToken);
            var evidence = MergeEvidence(message.Id, message.ChatId, message.TimestampUtc,
                message.IntakeReceiptId, WhatsAppContentTypes.IsPicture(message.MessageType, message.MimeType), windows);
            if (evidence is not null)
            {
                return evidence;
            }
        }

        // The reader quotes the bare stanza id; a stored message's id is
        // "{fromMe}_{chatJid}_{stanzaId}" with the author's jid after it in a group.
        var stanzaId = message.QuotedStanzaId?.Trim();
        var stanzaSuffix = "_" + stanzaId;
        var stanzaMiddle = stanzaSuffix + "_";
        var quoted = string.IsNullOrEmpty(stanzaId)
            ? []
            : await LinkedCaseIdsAsync(
                context,
                context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(item => item.ChatId == message.ChatId
                        && (item.ProviderMessageId == stanzaId
                            || item.ProviderMessageId.EndsWith(stanzaSuffix)
                            || item.ProviderMessageId.Contains(stanzaMiddle)))
                    .Select(item => item.Id),
                cancellationToken);

        // The message's own words: a Case's reference or a claim reference
        // they name, and the one registration they name.
        var claimTokens = MailClaimReferenceTokens.Extract(message.Body, message.Caption, message.FileName);
        var (claimCaseIds, matchedClaimTokens) = await EfIntakeMutationStore.ClaimReferenceCaseIdsAsync(
            context, claimTokens, cancellationToken);
        var tokens = claimTokens.ToArray();
        var referenced = tokens.Length == 0
            ? []
            : await context.Cases
                .AsNoTracking()
                .Where(item => tokens.Contains(item.Reference)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => new { item.Id, item.Reference })
                .ToListAsync(cancellationToken);
        var referenceCaseIds = claimCaseIds.Concat(referenced.Select(item => item.Id)).Distinct().ToArray();

        var text = string.Join('\n', new[] { message.Body, message.Caption, message.FileName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        var registrationCaseIds = MessageRegistrationExtractor.Extract(
                text,
                matchedClaimTokens.Concat(referenced.Select(item => item.Reference))) is [var registration]
            ? RegistrationCaseNarrower.Narrow(
                await EfIntakeMutationStore.RegistrationCandidatesAsync(context, registration, cancellationToken),
                null)
            : [];

        // Every set is cut once to the Cases that can take a link, because the
        // policy cannot tell the difference.
        var linkable = await LinkableCaseIdsAsync(
            context,
            [.. quoted, .. referenceCaseIds, .. registrationCaseIds],
            cancellationToken);
        return new(
            message.Id,
            [.. quoted.Where(linkable.Contains)],
            [.. referenceCaseIds.Where(linkable.Contains)],
            [.. registrationCaseIds.Where(linkable.Contains)],
            []);
    }

    internal sealed record MergeWindow(Guid CaseId, IntakeChatWindow Chat, HashSet<Guid> Receipts);

    internal sealed record MergeCorrespondence(Guid[] MessageIds, MergeWindow Current, MergeWindow[] Earlier)
    {
        public MergeWindow[] Windows { get; } = [.. Earlier, Current];
    }

    internal sealed record LockedMessage(
        Guid Id, Guid ChatId, DateTimeOffset TimestampUtc, Guid? IntakeReceiptId,
        DateTimeOffset? RevokedAtUtc, string TriageDisposition, string MessageType, string? MimeType);

    /// <summary>
    /// Discover the burst, its neighbours and competing windows before the
    /// merge takes any serializable locks. This read grants no right to link.
    /// </summary>
    internal static async Task<MergeCorrespondence?> ReadAtMergeAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid[] receiptIds,
        CancellationToken cancellationToken)
    {
        var tokens = await EfImageSourceResolution.MemberTokensAsync(context, receiptIds, cancellationToken);
        var chat = await EfImageSourceResolution.WindowAsync(context, tokens, cancellationToken);
        if (chat is null)
        {
            return null;
        }

        var messages = chat.Messages(context);
        var page = await messages.Select(message => new { message.Id, message.TimestampUtc }).ToArrayAsync(cancellationToken);
        if (page.Length == 0)
        {
            return null;
        }
        // A message can arrive between merges before the sweep sees it. An
        // earlier photograph takes priority and shared chat waits for staff.
        var earlier = page.All(row => chat.Members.Contains(row.Id))
            ? []
            : await CompletedWindowsAsync(context, messages, page.Min(row => row.TimestampUtc), cancellationToken);
        return new(page.Select(row => row.Id).ToArray(), new(caseId, chat, receiptIds.ToHashSet()),
            earlier.Where(window => window.Chat.ChatId == chat.ChatId).ToArray());
    }

    /// <summary>Take the marks' and links' message locks before any Case or receipt locks.</summary>
    internal static Task<LockedMessage[]> LockAtMergeAsync(
        PegasusDbContext context, MergeCorrespondence? correspondence, Guid[] frozen, CancellationToken cancellationToken)
    {
        // A revoked first message can leave a frozen burst without a chat
        // window. Lock every member without extending the window we link.
        var ids = correspondence?.MessageIds ?? [];
        return LockWindowsAsync(context, frozen.Length == 0 ? ids : [.. ids.Union(frozen).Order()],
            correspondence?.Windows ?? [], cancellationToken);
    }

    /// <summary>The merge owns the transaction, the receipt checks and the destination Case lock.</summary>
    internal static async Task LinkAtMergeAsync(
        PegasusDbContext context, MergeCorrespondence correspondence, LockedMessage[] messages, Guid[] receiptIds,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        // A late registration may have changed the burst since the plain
        // read. Retry the entire transition with a fresh context and window.
        if (!correspondence.Current.Receipts.SetEquals(receiptIds))
        {
            throw new DbUpdateConcurrencyException("The registered image receipts changed before merge.");
        }
        await LinkWindowsAsync(context, correspondence.MessageIds, correspondence.Windows, messages,
            nowUtc, cancellationToken);
    }

    public Task<WhatsAppMergePass> LinkMergedCorrespondenceAsync(
        IReadOnlyList<WhatsAppAssociationPosition> positions, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkMergedCorrespondenceOnceAsync(positions, nowUtc, token), cancellationToken);

    private async Task<WhatsAppMergePass> LinkMergedCorrespondenceOnceAsync(
        IReadOnlyList<WhatsAppAssociationPosition> positions, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (positions.Count == 0)
        {
            return new(new HashSet<Guid>(), 0);
        }
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var messageIds = positions.Select(position => position.MessageId).ToArray();
        var windows = await CompletedWindowsAsync(context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(row => messageIds.Contains(row.Id)),
            positions.Min(position => position.TimestampUtc), cancellationToken);
        // Time alone can match a different chat. Take no message locks for
        // unrelated rows and no write transaction for an empty intersection.
        windows = windows.Where(window => positions.Any(position =>
            window.Chat.Contains(position.ChatId, position.TimestampUtc))).ToArray();
        var matching = positions.Where(position => windows.Any(window =>
                window.Chat.Contains(position.ChatId, position.TimestampUtc)))
            .Select(position => position.MessageId).ToArray();
        if (matching.Length == 0)
        {
            return new(new HashSet<Guid>(), 0);
        }

        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var messages = await LockWindowsAsync(context, matching, windows, cancellationToken);
        var result = await LinkWindowsAsync(context, matching, windows, messages, nowUtc, cancellationToken);
        if (result.Linked > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // Candidate records overlap one of this page's message times. A WhatsApp
    // group starts at the first photograph, and each staged member carries its
    // own sent time. These are only bounds. The record's registered members,
    // retained anchor and actual window below decide the match.
    private static async Task<MergeWindow[]> CompletedWindowsAsync(
        PegasusDbContext context, IQueryable<RetainedWhatsAppMessageEntity> messages,
        DateTimeOffset earliest, CancellationToken cancellationToken)
    {
        // A record cannot predate its photographs. Seek from this point on
        // (LifecycleState, CreatedAtUtc) for the page and the merge alike.
        var createdFrom = earliest - ImageIntakeSource.CorrespondenceWindow;
        var minutes = ImageIntakeSource.CorrespondenceWindow.TotalMinutes;
        var merged = EfImageIntakeStore.ToCode(ImageInitiatedCaseState.MergedIntoInstructionCase);
        var whatsapp = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.WhatsApp);
        var records = await context.ImageIntakes.AsNoTracking()
            .Where(image => image.LifecycleState == merged && image.CreatedAtUtc >= createdFrom
                && image.MergedIntoCaseId != null
                && image.SourceChannel == whatsapp
                && messages.Any(message =>
                    (image.OriginReceipt.ReceivedAtUtc >= message.TimestampUtc.AddMinutes(-minutes)
                        && image.OriginReceipt.ReceivedAtUtc <= message.TimestampUtc.AddMinutes(minutes))
                    || (image.SubmissionGroupId != null && context.IntakeSubmissionGroupMembers.Any(member =>
                        member.GroupId == image.SubmissionGroupId
                        && member.Group.ReceivedAtUtc <= message.TimestampUtc.AddMinutes(minutes)
                        && context.IntakeStagedReceipts.Any(staged => staged.Id == member.StagedReceiptId
                            && staged.ReceivedAtUtc >= message.TimestampUtc.AddMinutes(-minutes))))))
            .Select(image => new
            {
                image.Id, image.OriginReceiptId, image.SubmissionGroupId, CaseId = image.MergedIntoCaseId!.Value
            })
            .ToArrayAsync(cancellationToken);
        if (records.Length == 0)
        {
            return [];
        }

        // Every merged Case takes part in overlaps. Only the actual write
        // requires a linkable destination.
        var groupIds = records.Where(item => item.SubmissionGroupId.HasValue)
            .Select(item => item.SubmissionGroupId!.Value).Distinct().ToArray();
        var groups = await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(
            context, groupIds, registeredOnly: true, cancellationToken);
        var receipts = records.ToDictionary(item => item.Id, item =>
        {
            var members = item.SubmissionGroupId is { } group && groups.TryGetValue(group, out var rows)
                ? rows.Select(row => row.ProcessedReceiptId).ToHashSet()
                : [];
            members.Add(item.OriginReceiptId);
            return members;
        });

        var receiptIds = receipts.Values.SelectMany(ids => ids).Distinct().ToArray();
        var tokens = await EfImageSourceResolution.TokensByReceiptAsync(context, receiptIds, cancellationToken);
        var windows = await EfImageSourceResolution.WindowsAsync(context,
            receipts.ToDictionary(pair => pair.Key, pair => pair.Value.Where(tokens.ContainsKey).Select(id => tokens[id]).ToArray()),
            cancellationToken);
        return records.Where(item => windows.ContainsKey(item.Id))
            .Select(item => new MergeWindow(item.CaseId, windows[item.Id], receipts[item.Id])).ToArray();
    }

    // A merge links its own photographs and the conversation near them. A
    // picture that is not one of its own is left as it was: it reaches a Case
    // only through its own set, its own evidence or staff.
    private static WhatsAppAssociationEvidence? MergeEvidence(
        Guid messageId, Guid chatId, DateTimeOffset sent, Guid? receiptId, bool picture, MergeWindow[] windows)
    {
        var photos = new List<Guid>();
        var nearby = new List<Guid>();
        foreach (var window in windows)
        {
            var chat = window.Chat;
            if (!chat.Contains(chatId, sent))
            {
                continue;
            }
            if (chat.Members.Contains(messageId)
                || (receiptId.HasValue && window.Receipts.Contains(receiptId.Value)))
            {
                photos.Add(window.CaseId);
            }
            else if (!picture)
            {
                nearby.Add(window.CaseId);
            }
        }

        return photos.Count == 0 && nearby.Count == 0 ? null
            : new(messageId, [], [], [], photos) { ImageCorrespondenceCaseIds = nearby };
    }

    private static async Task<LockedMessage[]> LockWindowsAsync(
        PegasusDbContext context, IReadOnlyList<Guid> messageIds, MergeWindow[] windows,
        CancellationToken cancellationToken)
    {
        var defining = windows.SelectMany(window => window.Chat.DefiningMessages).Distinct().ToArray();
        var messages = await WhatsAppMessageEligibility.Locked(context, [.. messageIds, .. defining.Select(item => item.Id)])
            .Select(row => new LockedMessage(
                row.Id, row.ChatId, row.TimestampUtc, row.IntakeReceiptId, row.RevokedAtUtc, row.TriageDisposition,
                row.MessageType, row.MimeType))
            .ToArrayAsync(cancellationToken);
        // A revoke or retention pass may have removed the anchor or another
        // photograph since discovery, or a reader may have corrected the time
        // of one (its stretch is then the wrong one). Recompute the window
        // before writing any links. Extra locked keys never expand the sweep
        // page.
        var current = messages.Where(row => row.RevokedAtUtc == null)
            .ToDictionary(row => row.Id, row => row.TimestampUtc);
        if (defining.Any(item => !current.TryGetValue(item.Id, out var sent) || sent != item.Sent))
        {
            throw new DbUpdateConcurrencyException("The chat changed before its photographs were linked.");
        }

        return messages;
    }

    private static async Task<WhatsAppMergePass> LinkWindowsAsync(
        PegasusDbContext context, IReadOnlyList<Guid> messageIds, MergeWindow[] windows,
        LockedMessage[] messages, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var candidates = messageIds.ToHashSet();
        var linkable = await LinkableCaseIdsAsync(context, windows.Select(window => window.CaseId).ToArray(), cancellationToken);
        // Use the same single JSON parameter for the prior-link read.
        // A busy chat's full window can exceed SQL Server's parameter limit.
        var handled = await WhatsAppMessageEligibility.PreviouslyLinkedAsync(context, messageIds, cancellationToken);
        var linked = 0;
        foreach (var message in messages)
        {
            if (!candidates.Contains(message.Id) || handled.Contains(message.Id) || message.RevokedAtUtc.HasValue)
            {
                continue;
            }
            var evidence = MergeEvidence(message.Id, message.ChatId, message.TimestampUtc, message.IntakeReceiptId,
                WhatsAppContentTypes.IsPicture(message.MessageType, message.MimeType), windows);
            if (evidence is null)
            {
                if (message.TriageDisposition != EfWhatsAppStore.UndecidedDisposition)
                {
                    handled.Add(message.Id);
                }
                continue;
            }
            handled.Add(message.Id);
            if (WhatsAppCaseAssociationPolicy.SelectTarget(evidence) is { } target && linkable.Contains(target.CaseId))
            {
                AddAutomaticLink(context, message.Id, target, nowUtc);
                linked++;
            }
        }
        return new(handled, linked);
    }

    public Task<bool> LinkAutomaticallyAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkAutomaticallyOnceAsync(messageId, target, nowUtc, token),
            cancellationToken);

    private async Task<bool> LinkAutomaticallyOnceAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        // Another run, staff or the classifier may have linked, unlinked or
        // decided it since it was read: the row is held from here, and a mark
        // made in the meantime stands.
        var message = (await WhatsAppMessageEligibility.LockAsync(context, [messageId], track: false, cancellationToken))
            .GetValueOrDefault(messageId);
        if (message is null
            || message.RevokedAtUtc is not null
            || !string.Equals(message.TriageDisposition, EfWhatsAppStore.UndecidedDisposition, StringComparison.Ordinal)
            || !(await LinkableCaseIdsAsync(context, [target.CaseId], cancellationToken)).Contains(target.CaseId)
            || await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AnyAsync(item => item.MessageId == messageId, cancellationToken))
        {
            return false;
        }

        AddAutomaticLink(context, messageId, target, nowUtc);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static void AddAutomaticLink(
        PegasusDbContext context, Guid messageId, WhatsAppAssociationTarget target, DateTimeOffset nowUtc)
    {
        var operationKey = $"whatsapp-association:{messageId:N}";
        context.Set<WhatsAppMessageCaseLinkEntity>().Add(new()
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = target.CaseId,
            LinkedByActor = SystemActorId,
            LinkedAtUtc = nowUtc,
            LinkReason = target.Reason,
            PolicyKey = WhatsAppCaseAssociationPolicy.PolicyKey,
            PolicyVersion = WhatsAppCaseAssociationPolicy.PolicyVersion,
            OperationKey = operationKey
        });
        EfOrganizationAdministration.AddHistory(
            context,
            "case",
            target.CaseId,
            "whatsapp_message_linked",
            SystemActor,
            operationKey,
            nowUtc,
            target.Reason,
            null,
            new LinkHistory([messageId], target.Reason),
            PolicyVersion);
    }

    public Task<WhatsAppLinkMessagesResult> LinkAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkOnceAsync(request, nowUtc, token),
            cancellationToken);

    public async Task<WhatsAppCaseLinkReplay?> FindLinkReplayAsync(
        Guid caseId, string operationKey, string requestHash, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var receipt = await context.Set<WhatsAppCaseLinkReplayEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.CaseId == caseId && item.OperationKey == operationKey, cancellationToken);
        if (receipt is null) return null;
        RequireLinkReplay(receipt, operationKey, requestHash);
        return new(receipt.ResultJson is null ? null : JsonSerializer.Deserialize<WhatsAppCaseLinkCompletion>(receipt.ResultJson, ReceiptJson));
    }

    public async Task CompleteLinkReplayAsync(
        Guid caseId, string operationKey, string requestHash, WhatsAppCaseLinkCompletion completion, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var receipt = await context.Set<WhatsAppCaseLinkReplayEntity>()
            .SingleAsync(item => item.CaseId == caseId && item.OperationKey == operationKey, cancellationToken);
        RequireLinkReplay(receipt, operationKey, requestHash);
        receipt.ResultJson ??= JsonSerializer.Serialize(completion, ReceiptJson);
        await context.SaveChangesAsync(cancellationToken);
    }

    private static void RequireLinkReplay(WhatsAppCaseLinkReplayEntity receipt, string operationKey, string requestHash)
    {
        if (!string.Equals(receipt.OperationKey, operationKey, StringComparison.Ordinal)
            || !CaseOperationReplay.FixedTimeEquals(receipt.RequestHash, requestHash))
        {
            throw new CaseOperationConflictException(receipt.CaseId, operationKey);
        }
    }

    // A completed batch only reports what stands now and why the first call skipped
    // an unlinked message. Eligibility can change without the message version moving.
    private static async Task<WhatsAppLinkMessagesResult> ReadEligibleReplayAsync(
        PegasusDbContext context, Guid caseId, Guid[] messageIds, WhatsAppCaseLinkReplayEntity receipt,
        CancellationToken cancellationToken)
    {
        var skipped = JsonSerializer.Deserialize<WhatsAppCaseLinkCompletion>(receipt.ResultJson ?? throw new JsonException(), ReceiptJson)
            ?.Skipped ?? throw new JsonException();
        var links = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            .Where(link => messageIds.Contains(link.MessageId))
            .Select(link => new { link.MessageId, link.CaseId, link.UnlinkedAtUtc })
            .ToListAsync(cancellationToken);
        var byMessage = links.ToLookup(link => link.MessageId);
        var outcomes = new List<WhatsAppLinkMessageResult>(messageIds.Length);
        foreach (var id in messageIds)
        {
            var history = byMessage[id].ToArray();
            var outcome = history.Length == 0 ? skipped.GetValueOrDefault(id, WhatsAppLinkMessageOutcome.NotFound)
                : history.Any(link => link.CaseId == caseId && link.UnlinkedAtUtc == null) ? WhatsAppLinkMessageOutcome.AlreadyLinked
                : history.Any(link => link.UnlinkedAtUtc == null) ? WhatsAppLinkMessageOutcome.StandsLinked
                : WhatsAppLinkMessageOutcome.WasUnlinked;
            outcomes.Add(new(id, outcome));
        }
        return new(0, outcomes.Count(item => item.Outcome == WhatsAppLinkMessageOutcome.AlreadyLinked), outcomes)
        {
            IsReplay = true
        };
    }

    private async Task<WhatsAppLinkMessagesResult> LinkOnceAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var messageIds = request.MessageIds.ToArray();
        // Every link holds its messages from here, as a mark and the rule's
        // own link do, so the writers of one message stand in order.
        var messages = await WhatsAppMessageEligibility.LockAsync(context, messageIds, track: false, cancellationToken);

        if (request.CallerRequestHash is not null || request.FollowOnLease is not null)
        {
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        }

        WhatsAppCaseLinkReplayEntity? receipt = null;
        if (request.CallerRequestHash is { } hash)
        {
            receipt = await context.Set<WhatsAppCaseLinkReplayEntity>().AsNoTracking()
                .SingleOrDefaultAsync(item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey, cancellationToken);
            if (receipt is not null)
            {
                RequireLinkReplay(receipt, request.OperationKey, hash);
                if (request.EligibleOnly)
                    return await ReadEligibleReplayAsync(context, request.CaseId, messageIds, receipt, cancellationToken);
            }
        }

        // A supplied token has not been proved by a fresh claim. Only an accepted link
        // can leave a receipt that lets a later call recover the filing or chase.
        if (request.FollowOnLease is { } lease)
        {
            var workflow = await context.CaseWorkflows.AsNoTracking()
                .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
                ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.CaseNotFound);
            CaseMutationGuard.Require(workflow, request.Actor, lease.ExpectedVersion, lease.Token, nowUtc);
        }

        if (request.EligibleOnly)
        {
            // A caller acting only on what it read links to an open Case only,
            // and reads which under the Case's own lock, held to the end of the
            // write: its workflow row must exist, be at a known
            // stage and not have ended (cancelled, rejected, created in error,
            // its source e-mail unlinked). A Triage Case, which has no
            // workflow, is not its target; the state cannot change between this
            // read and the link's commit.
            await RequireOpenCaseForGuardedLinkAsync(context, request.CaseId, cancellationToken);
        }
        else if (!(await LinkableCaseIdsAsync(context, [request.CaseId], cancellationToken)).Contains(request.CaseId))
        {
            throw new WhatsAppCaseLinkException(
                await context.Cases.AnyAsync(item => item.Id == request.CaseId, cancellationToken)
                    ? WhatsAppCaseLinkError.CaseNotLinkable
                    : WhatsAppCaseLinkError.CaseNotFound);
        }

        if (!request.EligibleOnly && messages.Count != messageIds.Length)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.MessageNotFound);
        }

        // A repeated request cannot undo an unlink. Staff can confirm
        // a link made only because of nearby chat or an album sibling.
        // Keep that row, including any file, chase or query it names.
        var keys = messageIds.ToDictionary(id => id, id => $"{request.OperationKey}:{id:N}");
        var keyValues = keys.Values.ToArray();
        var onCase = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsTracking()
            .Where(item => item.CaseId == request.CaseId
                && ((item.UnlinkedAtUtc == null && messageIds.Contains(item.MessageId))
                    || keyValues.Contains(item.OperationKey)))
            .ToListAsync(cancellationToken);
        var standing = onCase.Where(item => item.UnlinkedAtUtc == null).ToDictionary(item => item.MessageId);
        var replayed = onCase.Where(item => keys.TryGetValue(item.MessageId, out var key) && key == item.OperationKey)
            .Select(item => item.MessageId).ToHashSet();

        // A request acting only on what it read holds the messages and
        // reads each one as it is now: a message that was linked elsewhere,
        // unlinked, decided, revoked, edited or moved out of the shown chats
        // since it was read is left and reported, as is one the automatic
        // association is about to link to another Case.
        HashSet<Guid> shownChats = [];
        List<(Guid MessageId, Guid CaseId, DateTimeOffset? UnlinkedAtUtc)> otherLinks = [];
        if (request.EligibleOnly)
        {
            shownChats = await WhatsAppMessageEligibility.ShownChatIdsAsync(
                context, messages.Values.Select(item => item.ChatId), cancellationToken);
            otherLinks = (await context.Set<WhatsAppMessageCaseLinkEntity>()
                    .AsNoTracking()
                    .Where(item => messageIds.Contains(item.MessageId))
                    .Select(item => new { item.MessageId, item.CaseId, item.UnlinkedAtUtc })
                    .ToListAsync(cancellationToken))
                .Select(item => (item.MessageId, item.CaseId, item.UnlinkedAtUtc))
                .ToList();
        }

        var written = new List<Guid>();
        var outcomes = new List<WhatsAppLinkMessageResult>(messageIds.Length);
        foreach (var messageId in messageIds)
        {
            if (!request.EligibleOnly && messages[messageId].RevokedAtUtc is not null && !replayed.Contains(messageId))
            {
                outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.Revoked));
                continue;
            }

            if (standing.TryGetValue(messageId, out var nearby) || replayed.Contains(messageId))
            {
                if (!request.EligibleOnly && request.Actor.Kind == ActorKind.Staff && !replayed.Contains(messageId)
                    && nearby is { LinkedByActor: SystemActorId }
                    && nearby.LinkReason is WhatsAppCaseAssociationPolicy.ImageCorrespondenceReason
                        or WhatsAppCaseAssociationPolicy.BurstOrAlbumSiblingReason)
                {
                    nearby.LinkedByActor = request.Actor.SubjectId;
                    nearby.LinkedAtUtc = nowUtc;
                    nearby.LinkReason = request.Reason ?? DefaultManualReason;
                    nearby.OperationKey = keys[messageId];
                    nearby.PolicyKey = null;
                    nearby.PolicyVersion = null;
                    written.Add(messageId);
                }
                outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.AlreadyLinked));
                continue;
            }

            if (request.EligibleOnly)
            {
                if (!messages.TryGetValue(messageId, out var message))
                {
                    outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.NotFound));
                    continue;
                }

                if (otherLinks.Any(link => link.MessageId == messageId && link.UnlinkedAtUtc == null))
                {
                    outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.StandsLinked));
                    continue;
                }

                if (otherLinks.Any(link => link.MessageId == messageId))
                {
                    outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.WasUnlinked));
                    continue;
                }

                var refused = WhatsAppMessageEligibility.OutcomeOf(
                    message, shownChats.Contains(message.ChatId), request.ExpectedVersions!.GetValueOrDefault(messageId));
                if (refused is not null)
                {
                    outcomes.Add(new(messageId, refused.Value));
                    continue;
                }

                // A photograph whose burst is still settling, or whose intake
                // record may still merge, is the rule's until it is finished.
                if (!await WhatsAppMessageEligibility.RuleFinishedAsync(context, message, cancellationToken))
                {
                    outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.BurstPending));
                    continue;
                }

                // The rule's own evidence, read now: the Case it would link
                // is the only one this link may make; another waits for it.
                if (await WhatsAppMessageEligibility.RuleTargetAsync(context, messageId, cancellationToken) is { } rule
                    && rule.CaseId != request.CaseId)
                {
                    outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.RulePointsElsewhere));
                    continue;
                }
            }

            context.Set<WhatsAppMessageCaseLinkEntity>().Add(new()
            {
                Id = Guid.NewGuid(),
                MessageId = messageId,
                CaseId = request.CaseId,
                LinkedByActor = request.Actor.SubjectId,
                LinkedAtUtc = nowUtc,
                LinkReason = request.Reason ?? DefaultManualReason,
                OperationKey = keys[messageId]
            });
            written.Add(messageId);
            outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.Linked));
        }

        if (!request.EligibleOnly && outcomes.All(item => item.Outcome == WhatsAppLinkMessageOutcome.Revoked))
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.ActionNotApplicable);
        }

        if (request.CallerRequestHash is { } callerHash && receipt is null && (!request.EligibleOnly || written.Count > 0))
        {
            context.Set<WhatsAppCaseLinkReplayEntity>().Add(new()
            {
                CaseId = request.CaseId,
                OperationKey = request.OperationKey,
                RequestHash = callerHash,
                LinkedAtUtc = nowUtc,
                ResultJson = request.EligibleOnly ? JsonSerializer.Serialize(new WhatsAppCaseLinkCompletion(false)
                {
                    Skipped = outcomes.Where(item => item.Outcome is not (WhatsAppLinkMessageOutcome.Linked or WhatsAppLinkMessageOutcome.AlreadyLinked))
                        .ToDictionary(item => item.MessageId, item => item.Outcome)
                }, ReceiptJson) : null
            });
        }

        if (written.Count > 0)
        {
            EfOrganizationAdministration.AddHistory(
                context,
                "case",
                request.CaseId,
                "whatsapp_message_linked",
                request.Actor,
                request.OperationKey,
                nowUtc,
                request.Reason,
                null,
                new LinkHistory(written, request.Reason ?? DefaultManualReason),
                PolicyVersion);
        }

        if (written.Count > 0 || request.CallerRequestHash is not null)
            await context.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        // Already linked is only that: a message the guard left (changed, decided, not found…) is neither.
        return new(outcomes.Count(item => item.Outcome == WhatsAppLinkMessageOutcome.Linked),
            outcomes.Count(item => item.Outcome == WhatsAppLinkMessageOutcome.AlreadyLinked), outcomes);
    }

    public Task<WhatsAppUnlinkResult> UnlinkAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => UnlinkOnceAsync(request, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppUnlinkResult> UnlinkOnceAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var link = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.MessageId == request.MessageId
                    && item.UnlinkedAtUtc == null,
                cancellationToken);
        if (link is null)
        {
            // The same request sent again has already done it.
            var caseKey = request.CaseId.ToString("D");
            if (await context.ActionHistory.AnyAsync(
                    item => item.AggregateType == "case"
                        && item.AggregateId == caseKey
                        && item.EventKind == "whatsapp_message_unlinked"
                        && item.CorrelationId == request.OperationKey,
                    cancellationToken))
            {
                return new(true);
            }

            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        }

        link.UnlinkedAtUtc = nowUtc;
        link.UnlinkedByActor = request.Actor.SubjectId;
        link.UnlinkReason = request.Reason;
        EfOrganizationAdministration.AddHistory(
            context,
            "case",
            request.CaseId,
            "whatsapp_message_unlinked",
            request.Actor,
            request.OperationKey,
            nowUtc,
            request.Reason,
            new LinkHistory([request.MessageId], link.LinkReason),
            new LinkHistory([request.MessageId], request.Reason ?? DefaultManualReason),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(false);
    }

    /// <summary>The Cases the given messages stand linked to now.</summary>
    private static async Task<Guid[]> LinkedCaseIdsAsync(
        PegasusDbContext context,
        IQueryable<Guid> messageIds,
        CancellationToken cancellationToken) =>
        await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .Where(link => link.UnlinkedAtUtc == null && messageIds.Contains(link.MessageId))
            .Select(link => link.CaseId)
            .Distinct()
            .ToArrayAsync(cancellationToken);

    /// <summary>
    /// The guarded link's Case, read under a lock held to the commit: the
    /// workflow row (<c>UPDLOCK, HOLDLOCK</c>, the Case's own lock as the
    /// other Case stores take it). Only a workflow at a known,
    /// unended stage is open; no row (a Triage Case), an unknown state or an
    /// ended one is refused.
    /// </summary>
    private static async Task RequireOpenCaseForGuardedLinkAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var workflow = await context.CaseWorkflows
            .FromSqlInterpolated($"SELECT * FROM [CaseWorkflows] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId}")
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (workflow is not null
            && Enum.TryParse<CaseLifecycleState>(workflow.State, out var lifecycle)
            && Enum.IsDefined(lifecycle)
            && !CaseLifecycleRules.IsTerminal(lifecycle))
        {
            return;
        }

        var exists = workflow is not null
            || await context.Cases.AsNoTracking().AnyAsync(item => item.Id == caseId, cancellationToken);
        throw new WhatsAppCaseLinkException(exists ? WhatsAppCaseLinkError.CaseNotLinkable : WhatsAppCaseLinkError.CaseNotFound);
    }

    /// <summary>
    /// Of the given Cases, those that can take a link: one with a
    /// workflow, or a Triage Case (a reply links to a Triage as it links to a
    /// Case).
    /// </summary>
    private static async Task<HashSet<Guid>> LinkableCaseIdsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken)
    {
        var candidates = caseIds.Distinct().ToArray();
        if (candidates.Length == 0)
        {
            return [];
        }

        return (await context.Cases
                .AsNoTracking()
                .Where(item => candidates.Contains(item.Id)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => item.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private sealed record LinkHistory(IReadOnlyList<Guid> MessageIds, string Reason);
}
