using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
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
    internal const string SystemActorId = "whatsapp-association";
    private const string DefaultManualReason = "staff";
    // Bumped with WhatsAppCaseAssociationPolicy.PolicyVersion when the image
    // signal was added; rows and history written before keep their version.
    private const string PolicyVersion = "whatsapp-case-association/v2";
    private static readonly ActionActor SystemActor = ActionActor.SystemWorker(SystemActorId);

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
        WhatsAppAssociationPosition? after,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var hasAfter = after is not null;
        var afterAt = after?.TimestampUtc ?? DateTimeOffset.MinValue;
        var afterId = after?.MessageId ?? Guid.Empty;
        var rows = await EfWhatsAppReads.Undecided(context, context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking())
            .Where(message => !hasAfter
                    || message.TimestampUtc > afterAt
                    || (message.TimestampUtc == afterAt && message.Id.CompareTo(afterId) > 0))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Take(maximum)
            .Select(message => new { message.TimestampUtc, message.Id })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(row => new WhatsAppAssociationPosition(row.TimestampUtc, row.Id))];
    }

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
        DateTimeOffset? sinceUtc,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = EfWhatsAppReads.Undecided(context, context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking());
        if (sinceUtc is { } since)
        {
            query = query.Where(message => message.RetainedAtUtc >= since);
        }

        var rows = await query
            .OrderByDescending(message => message.RetainedAtUtc)
            .ThenByDescending(message => message.TimestampUtc)
            .ThenByDescending(message => message.Id)
            .Take(maximum)
            .Select(message => new { message.TimestampUtc, message.Id })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(row => new WhatsAppAssociationPosition(row.TimestampUtc, row.Id))];
    }

    public async Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadEvidenceWithAsync(context, messageId, cancellationToken);
    }

    /// <summary>
    /// The signals for one message, read in the caller's context so that a
    /// write holding the message can ask what the rule would do with it now.
    /// </summary>
    internal static async Task<WhatsAppAssociationEvidence?> ReadEvidenceWithAsync(
        PegasusDbContext context,
        Guid messageId,
        CancellationToken cancellationToken)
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
                item.FromMe,
                IsGroup = context.Set<WhatsAppChatEntity>().Any(chat => chat.Id == item.ChatId && chat.IsGroup),
                item.AuthorJid,
                item.TimestampUtc,
                item.QuotedStanzaId,
                item.ParentAlbumMessageKey,
                item.Body,
                item.Caption,
                item.FileName,
                item.IntakeReceiptId
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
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

        var burstFrom = message.TimestampUtc.AddSeconds(-WhatsAppCaseAssociationPolicy.BurstSeconds);
        var burstTo = message.TimestampUtc.AddSeconds(WhatsAppCaseAssociationPolicy.BurstSeconds);
        var album = message.ParentAlbumMessageKey;
        var author = message.AuthorJid;
        var fromMe = message.FromMe;
        // In a group, an inbound message with no author could be anyone's.
        var canBurst = !message.IsGroup || fromMe || author != null;
        var siblings = await LinkedCaseIdsAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.ChatId == message.ChatId
                    && item.Id != message.Id
                    && ((album != null && item.ParentAlbumMessageKey == album)
                        || (canBurst
                            && item.FromMe == fromMe
                            && item.AuthorJid == author
                            && item.TimestampUtc >= burstFrom
                            && item.TimestampUtc <= burstTo)))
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
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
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

        // The Case the message's own photograph is on: the Vehicle images
        // record whose completed merge put it there. The receipt association
        // alone is not evidence: the pairing writes one per member before the
        // merge, which can still fail or give way.
        var imageOnCaseCaseIds = message.IntakeReceiptId is { } receiptId
            && await EfImageIntakeStore.FindMergedCaseAsync(context, receiptId, cancellationToken) is { } mergedCaseId
                ? new[] { mergedCaseId }
                : [];

        // Every set is cut once to the Cases that can take a link, because the
        // policy cannot tell the difference.
        var linkable = await LinkableCaseIdsAsync(
            context,
            [.. quoted, .. siblings, .. referenceCaseIds, .. registrationCaseIds, .. imageOnCaseCaseIds],
            cancellationToken);
        return new(
            message.Id,
            [.. quoted.Where(linkable.Contains)],
            [.. siblings.Where(linkable.Contains)],
            [.. referenceCaseIds.Where(linkable.Contains)],
            [.. registrationCaseIds.Where(linkable.Contains)],
            [.. imageOnCaseCaseIds.Where(linkable.Contains)]);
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
            || await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AnyAsync(item => item.MessageId == messageId, cancellationToken)
            || !(await LinkableCaseIdsAsync(context, [target.CaseId], cancellationToken)).Contains(target.CaseId))
        {
            return false;
        }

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
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<WhatsAppLinkMessagesResult> LinkAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkOnceAsync(request, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppLinkMessagesResult> LinkOnceAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        if (request.EligibleOnly)
        {
            // A caller acting only on what it read links to an open Case only,
            // and reads which under the Case's own lock, held to the end of the
            // write: its workflow row must exist, be unarchived, be at a known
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

        var messageIds = request.MessageIds.ToArray();
        // Every link holds its messages from here, as a mark and the rule's
        // own link do, so the writers of one message stand in order.
        var messages = await WhatsAppMessageEligibility.LockAsync(context, messageIds, track: false, cancellationToken);
        if (!request.EligibleOnly && messages.Count != messageIds.Length)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.MessageNotFound);
        }

        // A message already on the Case is left alone, and so is one this
        // request linked before and staff have since unlinked.
        var keys = messageIds.ToDictionary(id => id, id => $"{request.OperationKey}:{id:N}");
        var keyValues = keys.Values.ToArray();
        var onCase = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == request.CaseId
                && ((item.UnlinkedAtUtc == null && messageIds.Contains(item.MessageId))
                    || keyValues.Contains(item.OperationKey)))
            .Select(item => new { item.MessageId, item.OperationKey })
            .ToListAsync(cancellationToken);
        var settled = onCase.Select(item => item.MessageId).ToHashSet();
        var replayed = onCase.Where(item => keys.TryGetValue(item.MessageId, out var key) && key == item.OperationKey)
            .Select(item => item.MessageId).ToHashSet();

        // A request acting only on what it read holds the messages from here
        // and reads each one as it is now: a message that was linked elsewhere,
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

        var linked = new List<Guid>();
        var outcomes = new List<WhatsAppLinkMessageResult>(messageIds.Length);
        foreach (var messageId in messageIds)
        {
            if (!request.EligibleOnly && messages[messageId].RevokedAtUtc is not null && !replayed.Contains(messageId))
            {
                outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.Revoked));
                continue;
            }

            if (settled.Contains(messageId))
            {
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
            linked.Add(messageId);
            outcomes.Add(new(messageId, WhatsAppLinkMessageOutcome.Linked));
        }

        if (!request.EligibleOnly && outcomes.All(item => item.Outcome == WhatsAppLinkMessageOutcome.Revoked))
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.ActionNotApplicable);
        }

        if (linked.Count > 0)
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
                new LinkHistory(linked, request.Reason ?? DefaultManualReason),
                PolicyVersion);
            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        // Already linked is only that: a message the guard left (changed, decided, not found…) is neither.
        return new(linked.Count, outcomes.Count(item => item.Outcome == WhatsAppLinkMessageOutcome.AlreadyLinked), outcomes);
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
    /// other Case stores take it). Only an unarchived workflow at a known,
    /// unended stage is open; no row (a Triage Case), an unknown state, an
    /// archived or an ended one is refused.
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
            && workflow.ArchivedAtUtc is null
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
    /// Of the given Cases, those that can take a link: one with an open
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
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => item.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private sealed record LinkHistory(IReadOnlyList<Guid> MessageIds, string Reason);
}
