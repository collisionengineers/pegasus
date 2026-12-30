using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Pegasus's WhatsApp tables. A batch is applied in one save, so it lands
/// whole or not at all. Reader batches apply one at a time; retries also
/// handle concurrent changes by other writers.
/// </summary>
internal sealed class EfWhatsAppStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IWhatsAppMediaStaging? staging = null,
    WhatsAppMediaRequestCursor? mediaRequestCursor = null) : IWhatsAppStore
{
    private const string ConfirmedLinkState = "Confirmed";
    internal const string IngestLockResource = "whatsapp-ingest";
    internal const string UndecidedDisposition = "Undecided";
    private const int RequestedMediaPerAnswer = 100;
    private const int RequestedLinkedMediaPerAnswer = RequestedMediaPerAnswer / 2;
    private const int RecoveryProbeBudget = 100;
    private const int RecoveryClaimGroupBudget = 100;
    private const int RecoveryClaimPageSize = 20;
    private static readonly TimeSpan RecoveryProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly JsonSerializerOptions ReactionJson = new(JsonSerializerDefaults.Web);

    public async Task<WhatsAppApplyResult> ApplyBatchAsync(
        string readerId,
        WhatsAppIngestBatch batch,
        WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(readerId);
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(ownNumbers);
        await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(() => ApplyBatchOnceAsync(readerId, batch, ownNumbers, nowUtc, cancellationToken));
    }

    private async Task<WhatsAppApplyResult> ApplyBatchOnceAsync(
        string readerId, WhatsAppIngestBatch batch, WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            try
            {
                await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
                await context.Database.AcquireExclusiveAppLockAsync(transaction, IngestLockResource,
                    "Could not acquire the WhatsApp ingest lock", cancellationToken);
                var result = await ApplyAsync(context, readerId, batch, ownNumbers, nowUtc, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (DbUpdateException exception)
                when (attempt < 2
                    && (exception is DbUpdateConcurrencyException
                        || exception.GetBaseException() is SqlException { Number: 2601 or 2627 }))
            {
                // Another writer changed a shared row; apply again over it.
            }
        }
    }

    private static async Task<WhatsAppApplyResult> ApplyAsync(
        PegasusDbContext context,
        string readerId,
        WhatsAppIngestBatch batch,
        WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var identities = LastWins(batch.Identities, item => item.LidJid!);
        var chatInputs = LastWins(batch.Chats, item => item.ChatJid!);
        var rosters = LastWins(batch.Participants, item => item.GroupChatJid!);
        var messageInputs = (batch.Messages ?? []).ToList();
        var receiptInputs = (batch.Receipts ?? [])
            .GroupBy(item => (item.ProviderMessageId, item.ReceiverJid))
            .Select(group => group.Last())
            .ToList();

        await ApplyIdentitiesAsync(context, identities, nowUtc, cancellationToken);

        var chatJids = chatInputs.Select(item => item.ChatJid!)
            .Concat(rosters.Select(item => item.GroupChatJid!))
            .Concat(messageInputs.Select(item => item.ChatJid!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var chats = chatJids.Count == 0
            ? new Dictionary<string, WhatsAppChatEntity>(StringComparer.Ordinal)
            : await context.Set<WhatsAppChatEntity>()
                .Where(item => chatJids.Contains(item.ChatJid))
                .ToDictionaryAsync(item => item.ChatJid, StringComparer.Ordinal, cancellationToken);
        WhatsAppChatEntity ChatOf(string jid)
        {
            if (!chats.TryGetValue(jid, out var chat))
            {
                // A message or roster can name a chat the directory has not sent yet.
                chat = new WhatsAppChatEntity
                {
                    Id = Guid.NewGuid(),
                    ChatJid = jid,
                    DisplayName = jid,
                    IsGroup = jid.EndsWith("@g.us", StringComparison.Ordinal),
                    UpdatedAtUtc = nowUtc,
                    Version = 1
                };
                chats[jid] = chat;
                context.Set<WhatsAppChatEntity>().Add(chat);
            }

            return chat;
        }

        foreach (var input in chatInputs)
        {
            ApplyChat(ChatOf(input.ChatJid!), input);
        }

        foreach (var roster in rosters)
        {
            await ApplyRosterAsync(context, ChatOf(roster.GroupChatJid!), roster, cancellationToken);
        }

        var messageIds = messageInputs.Select(item => item.ProviderMessageId!)
            .Concat(receiptInputs.Select(item => item.ProviderMessageId!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var messages = messageIds.Count == 0
            ? new Dictionary<string, RetainedWhatsAppMessageEntity>(StringComparer.Ordinal)
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => messageIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal, cancellationToken);
        // A message Pegasus does not keep gets no row. One it already holds
        // still takes what the reader says of it, until the purge removes it.
        var parentTypes = await ParentTypesAsync(context, messageInputs, messages, chats, cancellationToken);
        messageInputs.RemoveAll(input => !messages.ContainsKey(input.ProviderMessageId!)
            && !WhatsAppContentTypes.IsKept(input.MessageType, parentTypes.GetValueOrDefault(input.ProviderMessageId!)));
        var accepted = 0;
        foreach (var input in messageInputs)
        {
            var chat = ChatOf(input.ChatJid!);
            if (!messages.TryGetValue(input.ProviderMessageId!, out var message))
            {
                message = new RetainedWhatsAppMessageEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = chat.Id,
                    ProviderMessageId = input.ProviderMessageId!,
                    MessageType = input.MessageType!,
                    TriageDisposition = UndecidedDisposition,
                    RetainedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc,
                    Version = 1
                };
                context.Set<RetainedWhatsAppMessageEntity>().Add(message);
                messages[message.ProviderMessageId] = message;
                accepted++;
            }

            ApplyMessage(message, input, ownNumbers);
        }

        var retainedMessageIds = messageInputs.Select(item => messages[item.ProviderMessageId!].Id).Distinct().ToList();
        var observations = await context.Set<WhatsAppMessageReaderObservationEntity>()
            .Where(item => item.ReaderId == readerId && retainedMessageIds.Contains(item.MessageId))
            .ToDictionaryAsync(item => item.MessageId, cancellationToken);
        var hasStoreChange = false;
        foreach (var group in messageInputs.GroupBy(item => item.ProviderMessageId!, StringComparer.Ordinal))
        {
            var messageId = messages[group.Key].Id;
            observations.TryGetValue(messageId, out var observation);
            var payloadJson = observation?.PayloadJson;
            // Rows created before fingerprints existed have no comparable baseline.
            var baseline = batch.IsBootstrapChunk || (observation is not null && payloadJson is null);
            foreach (var input in group)
            {
                payloadJson = MergeMessageEvidence(input, payloadJson, baseline, observation?.FirstSeenUtc, out var messageChanged);
                hasStoreChange |= messageChanged && !(batch.IsBootstrapChunk && observation is null);
                baseline = batch.IsBootstrapChunk;
            }
            if (observation is null)
            {
                context.Set<WhatsAppMessageReaderObservationEntity>().Add(new WhatsAppMessageReaderObservationEntity
                {
                    MessageId = messageId, ReaderId = readerId, FirstSeenUtc = nowUtc, LastSeenUtc = nowUtc, Version = 1,
                    PayloadJson = payloadJson
                });
            }
            else
            {
                observation.PayloadJson = payloadJson;
                observation.FirstSeenUtc = observation.FirstSeenUtc < nowUtc ? observation.FirstSeenUtc : nowUtc;
                observation.LastSeenUtc = observation.LastSeenUtc > nowUtc ? observation.LastSeenUtc : nowUtc;
                observation.Version++;
            }
        }

        // The files the office PC has cached are flagged first, on messages
        // this batch adds as well as on stored ones, so the count and the
        // version below see them.
        await ApplyCachedMediaAsync(context, batch.MediaCached, cancellationToken);

        // What changed on rows that were already stored, counted before the
        // receipts are applied.
        context.ChangeTracker.DetectChanges();
        var updated = 0;
        foreach (var entry in context.ChangeTracker.Entries()
                     .Where(item => item.State == EntityState.Modified)
                     .ToList())
        {
            switch (entry.Entity)
            {
                case RetainedWhatsAppMessageEntity message:
                    message.Version++;
                    message.UpdatedAtUtc = nowUtc;
                    updated++;
                    break;
                case WhatsAppChatEntity chat:
                    chat.Version++;
                    chat.UpdatedAtUtc = nowUtc;
                    break;
            }
        }

        await ApplyReceiptsAsync(context, receiptInputs, messages, cancellationToken);
        hasStoreChange |= await ObserveReceiptsAsync(context, readerId, receiptInputs, messages, batch.IsBootstrapChunk, cancellationToken);
        if (hasStoreChange)
        {
            var state = await context.Set<WhatsAppBridgeStateEntity>().SingleOrDefaultAsync(item => item.Id == readerId, cancellationToken);
            if (state is null)
            {
                context.Set<WhatsAppBridgeStateEntity>().Add(new WhatsAppBridgeStateEntity { Id = readerId, LastStoreChangeUtc = nowUtc });
            }
            else if (state.LastStoreChangeUtc is null || state.LastStoreChangeUtc < nowUtc)
            {
                state.LastStoreChangeUtc = nowUtc;
            }
        }
        return new(accepted, updated);
    }

    /// <summary>
    /// For each message the batch would add that names a parent in its own
    /// chat: the parent's type, from the batch itself or else from the store.
    /// </summary>
    private static async Task<Dictionary<string, string?>> ParentTypesAsync(
        PegasusDbContext context,
        List<WhatsAppMessageInput> inputs,
        Dictionary<string, RetainedWhatsAppMessageEntity> stored,
        Dictionary<string, WhatsAppChatEntity> chats,
        CancellationToken cancellationToken)
    {
        var children = inputs
            .Where(input => !string.IsNullOrEmpty(input.ParentAlbumMessageKey) && !stored.ContainsKey(input.ProviderMessageId!))
            .ToList();
        var parentTypes = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (children.Count == 0)
        {
            return parentTypes;
        }

        var inBatch = LastWins(inputs, input => input.ProviderMessageId!)
            .ToDictionary(input => input.ProviderMessageId!, StringComparer.Ordinal);
        var keys = children.Select(input => input.ParentAlbumMessageKey!)
            .Where(key => !inBatch.ContainsKey(key))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        List<HeldParent> held = keys.Count == 0
            ? []
            : await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                .Where(item => keys.Contains(item.ProviderMessageId))
                .Select(item => new HeldParent(item.ProviderMessageId, item.MessageType, item.ChatId))
                .ToListAsync(cancellationToken);
        var heldByKey = held.ToDictionary(item => item.ProviderMessageId, StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (inBatch.TryGetValue(child.ParentAlbumMessageKey!, out var sent))
            {
                parentTypes[child.ProviderMessageId!] =
                    string.Equals(sent.ChatJid, child.ChatJid, StringComparison.Ordinal) ? sent.MessageType : null;
            }
            else if (heldByKey.TryGetValue(child.ParentAlbumMessageKey!, out var parent)
                && chats.TryGetValue(child.ChatJid!, out var chat)
                && chat.Id == parent.ChatId)
            {
                parentTypes[child.ProviderMessageId!] = parent.MessageType;
            }
        }

        return parentTypes;
    }

    private static string MergeMessageEvidence(WhatsAppMessageInput input, string? previous, bool bootstrap,
        DateTimeOffset? firstSeenUtc, out bool changed)
    {
        var normalized = input with
        {
            RowId = null,
            IsMediaLocallyCached = false,
            FreshRegistrations = input.FreshRegistrations?.Order(StringComparer.Ordinal).ToArray(),
            QuotedRegistrations = input.QuotedRegistrations?.Order(StringComparer.Ordinal).ToArray(),
            Reactions = input.Reactions?.OrderBy(item => item.SenderJid, StringComparer.Ordinal)
                .ThenBy(item => item.Emoji, StringComparer.Ordinal).ThenBy(item => item.TimestampUtc).ToArray()
        };
        return MergeEvidence(normalized, previous, bootstrap, firstSeenUtc, out changed);
    }

    private static string MergeEvidence<T>(T input, string? previous, bool bootstrap,
        DateTimeOffset? firstSeenUtc, out bool changed)
    {
        var fields = previous is null
            ? new SortedDictionary<string, string>(StringComparer.Ordinal)
            : new SortedDictionary<string, string>(
                JsonSerializer.Deserialize<Dictionary<string, string>>(previous)
                    ?? throw new InvalidOperationException("Reader store evidence is invalid."),
                StringComparer.Ordinal);
        using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(input, ReactionJson));
        var root = document.RootElement;
        var previousEdit = fields.TryGetValue("latestEditTimestampUtc", out var editText)
            && DateTimeOffset.TryParse(editText, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsedEdit)
            ? parsedEdit : (DateTimeOffset?)null;
        var incomingEdit = root.TryGetProperty("latestEditTimestampUtc", out var editValue)
            && editValue.ValueKind == JsonValueKind.String && editValue.TryGetDateTimeOffset(out var parsedIncoming)
            ? parsedIncoming : (DateTimeOffset?)null;
        var olderEdit = previousEdit is not null && incomingEdit is not null && incomingEdit < previousEdit;
        var newerEdit = incomingEdit is not null
            && ((previousEdit is not null && incomingEdit > previousEdit)
                || (previousEdit is null && firstSeenUtc is not null && incomingEdit > firstSeenUtc));
        changed = false;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }
            if (property.Name is "latestEditTimestampUtc" or "revokedAtUtc" or "deliveredAtUtc" or "readAtUtc" or "playedAtUtc")
            {
                var incoming = property.Value.GetDateTimeOffset();
                var hasPrevious = fields.TryGetValue(property.Name, out var stored);
                if (!hasPrevious || incoming > DateTimeOffset.Parse(stored!, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None))
                {
                    fields[property.Name] = incoming.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
                    changed |= hasPrevious || !bootstrap || (firstSeenUtc is not null && incoming > firstSeenUtc);
                }
                continue;
            }
            if (olderEdit)
            {
                continue;
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(property.Value.GetRawText());
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!fields.TryGetValue(property.Name, out var previousDigest))
            {
                fields[property.Name] = digest;
                changed |= !bootstrap;
            }
            else if (!string.Equals(previousDigest, digest, StringComparison.Ordinal)
                && !olderEdit && (!bootstrap || newerEdit))
            {
                fields[property.Name] = digest;
                changed |= !bootstrap;
            }
        }
        return JsonSerializer.Serialize(fields);
    }

    private static async Task<bool> ObserveReceiptsAsync(
        PegasusDbContext context, string readerId, List<WhatsAppReceiptInput> inputs,
        Dictionary<string, RetainedWhatsAppMessageEntity> messages, bool bootstrap, CancellationToken cancellationToken)
    {
        var known = inputs.Where(item => messages.ContainsKey(item.ProviderMessageId!)).ToList();
        var messageIds = known.Select(item => messages[item.ProviderMessageId!].Id).Distinct().ToList();
        var existing = (await context.Set<WhatsAppReceiptReaderObservationEntity>()
                .Where(item => item.ReaderId == readerId && messageIds.Contains(item.MessageId))
                .ToListAsync(cancellationToken))
            .ToDictionary(item => (item.MessageId, item.ReceiverJid));
        var changed = false;
        foreach (var input in known)
        {
            var messageId = messages[input.ProviderMessageId!].Id;
            existing.TryGetValue((messageId, input.ReceiverJid!), out var observation);
            var payloadJson = MergeEvidence(new { input.DeliveredAtUtc, input.ReadAtUtc, input.PlayedAtUtc },
                observation?.PayloadJson, bootstrap, null, out var receiptChanged);
            changed |= receiptChanged;
            if (observation is null)
            {
                context.Set<WhatsAppReceiptReaderObservationEntity>().Add(new WhatsAppReceiptReaderObservationEntity
                {
                    MessageId = messageId, ReaderId = readerId, ReceiverJid = input.ReceiverJid!, PayloadJson = payloadJson, Version = 1
                });
            }
            else if (receiptChanged || !string.Equals(observation.PayloadJson, payloadJson, StringComparison.Ordinal))
            {
                observation.PayloadJson = payloadJson;
                observation.Version++;
            }
        }
        return changed;
    }

    private static async Task ApplyIdentitiesAsync(
        PegasusDbContext context,
        List<WhatsAppIdentityInput> inputs,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (inputs.Count == 0)
        {
            return;
        }

        var lids = inputs.Select(item => item.LidJid!).ToList();
        var existing = await context.Set<WhatsAppIdentityMappingEntity>()
            .Where(item => lids.Contains(item.LidJid))
            .ToDictionaryAsync(item => item.LidJid, StringComparer.Ordinal, cancellationToken);
        foreach (var input in inputs)
        {
            if (!existing.TryGetValue(input.LidJid!, out var identity))
            {
                identity = new WhatsAppIdentityMappingEntity { LidJid = input.LidJid! };
                context.Set<WhatsAppIdentityMappingEntity>().Add(identity);
            }

            identity.PhoneJid = WhatsAppIngestPolicy.Clip(input.PhoneJid, WhatsAppIngestPolicy.JidLength) ?? identity.PhoneJid;
            identity.NormalizedUkPhone = WhatsAppIngestPolicy.Clip(input.NormalizedUkPhone, WhatsAppIngestPolicy.PhoneLength) ?? identity.NormalizedUkPhone;
            identity.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength) ?? identity.DisplayName;
            identity.PushName = WhatsAppIngestPolicy.Clip(input.PushName, WhatsAppIngestPolicy.DisplayNameLength) ?? identity.PushName;
            identity.VerifiedBusinessName = WhatsAppIngestPolicy.Clip(input.VerifiedBusinessName, WhatsAppIngestPolicy.DisplayNameLength) ?? identity.VerifiedBusinessName;
            identity.IsAddressBookContact = input.IsAddressBookContact;
            identity.UpdatedAtUtc = nowUtc;
        }
    }

    /// <summary>
    /// The reader's facts about the chat. The staff-owned fields (the image
    /// override and the audit category) are never touched here.
    /// </summary>
    private static void ApplyChat(WhatsAppChatEntity chat, WhatsAppChatInput input)
    {
        chat.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength)
            ?? WhatsAppIngestPolicy.Clip(input.GroupSubject, WhatsAppIngestPolicy.DisplayNameLength)
            ?? chat.DisplayName;
        chat.IsGroup = input.IsGroup;
        chat.CounterpartyPhoneNormalized = WhatsAppIngestPolicy.Clip(input.CounterpartyPhoneNormalized, WhatsAppIngestPolicy.PhoneLength) ?? chat.CounterpartyPhoneNormalized;
        chat.GroupDescription = WhatsAppIngestPolicy.Clip(input.GroupDescription, WhatsAppIngestPolicy.GroupDescriptionLength) ?? chat.GroupDescription;
        chat.GroupOwnerJid = WhatsAppIngestPolicy.Clip(input.GroupOwnerJid, WhatsAppIngestPolicy.JidLength) ?? chat.GroupOwnerJid;
        chat.MemberCount = input.MemberCount ?? chat.MemberCount;
        chat.IsAnnounceOnly = input.IsAnnounceOnly;
        chat.LastActivityUtc = input.LastActivityUtc ?? chat.LastActivityUtc;
        chat.UnreadCount = input.UnreadCount;
        chat.UnreadMentionCount = input.UnreadMentionCount;
        chat.LastChatOpenedUtc = input.LastChatOpenedUtc ?? chat.LastChatOpenedUtc;
        chat.IsArchived = input.IsArchived;
        chat.IsMuted = input.IsMuted;
    }

    private static async Task ApplyRosterAsync(
        PegasusDbContext context,
        WhatsAppChatEntity chat,
        WhatsAppRosterInput roster,
        CancellationToken cancellationToken)
    {
        var members = LastWins(roster.Members, item => item.ParticipantJid!);
        var current = await context.Set<WhatsAppGroupParticipantEntity>()
            .Where(item => item.ChatId == chat.Id)
            .ToDictionaryAsync(item => item.ParticipantJid, StringComparer.Ordinal, cancellationToken);
        foreach (var input in members)
        {
            if (!current.TryGetValue(input.ParticipantJid!, out var participant))
            {
                participant = new WhatsAppGroupParticipantEntity
                {
                    ChatId = chat.Id,
                    ParticipantJid = input.ParticipantJid!
                };
                context.Set<WhatsAppGroupParticipantEntity>().Add(participant);
            }

            participant.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength) ?? participant.DisplayName;
            participant.PhoneNormalized = WhatsAppIngestPolicy.Clip(input.PhoneNormalized, WhatsAppIngestPolicy.PhoneLength) ?? participant.PhoneNormalized;
            participant.IsAdmin = input.IsAdmin;
            participant.IsSuperAdmin = input.IsSuperAdmin;
        }

        if (roster.ReplaceRoster)
        {
            var kept = members.Select(item => item.ParticipantJid!).ToHashSet(StringComparer.Ordinal);
            context.Set<WhatsAppGroupParticipantEntity>()
                .RemoveRange(current.Values.Where(item => !kept.Contains(item.ParticipantJid)));
        }
    }

    /// <summary>
    /// Everything the reader says about a message. A revocation and an edit
    /// time are never cleared by a later batch, a file once cached on the
    /// office PC stays marked, and reactions, registrations, an inline picture,
    /// a place, a poll's and an event's name it leaves out stay.
    /// </summary>
    private static void ApplyMessage(
        RetainedWhatsAppMessageEntity message,
        WhatsAppMessageInput input,
        WhatsAppOwnNumbers ownNumbers)
    {
        message.RowId = input.RowId ?? message.RowId;
        message.FromMe = input.FromMe;
        message.AuthorJid = WhatsAppIngestPolicy.Clip(input.AuthorJid, WhatsAppIngestPolicy.JidLength) ?? message.AuthorJid;
        message.SenderDisplayName = WhatsAppIngestPolicy.Clip(input.SenderDisplayName, WhatsAppIngestPolicy.DisplayNameLength) ?? message.SenderDisplayName;
        message.SenderPhoneNormalized = WhatsAppIngestPolicy.Clip(input.SenderPhoneNormalized, WhatsAppIngestPolicy.PhoneLength) ?? message.SenderPhoneNormalized;
        message.IsCollisionEngineersSender = ownNumbers.IsCollisionEngineers(input.FromMe, message.SenderPhoneNormalized);
        message.TimestampUtc = input.TimestampUtc;
        message.MessageType = WhatsAppIngestPolicy.Clip(input.MessageType, WhatsAppIngestPolicy.MessageTypeLength) ?? message.MessageType;
        message.Subtype = WhatsAppIngestPolicy.Clip(input.Subtype, WhatsAppIngestPolicy.SubtypeLength) ?? message.Subtype;
        message.AckStatus = input.AckStatus ?? message.AckStatus;
        message.IsUnreadInChat = input.IsUnreadInChat;
        // A revocation still removes the message's visible content. Otherwise,
        // an edit with evidence of a later time wins over an older or unversioned snapshot.
        var applyContent = input.RevokedAtUtc is not null
            || (message.RevokedAtUtc is null
                && (message.LatestEditTimestampUtc is null
                    || (input.LatestEditTimestampUtc is { } incomingEdit
                        && incomingEdit >= message.LatestEditTimestampUtc)));
        if (applyContent)
        {
            message.Body = input.RevokedAtUtc is null ? input.Body ?? message.Body : null;
            message.Caption = input.RevokedAtUtc is null ? input.Caption ?? message.Caption : null;
        }
        message.FileName = WhatsAppIngestPolicy.Clip(input.FileName, WhatsAppIngestPolicy.FileNameLength) ?? message.FileName;
        message.MimeType = WhatsAppIngestPolicy.Clip(input.MimeType, WhatsAppIngestPolicy.MimeTypeLength) ?? message.MimeType;
        message.FileSize = input.FileSize ?? message.FileSize;
        message.FileHash = WhatsAppIngestPolicy.Clip(input.FileHash, WhatsAppIngestPolicy.FileHashLength) ?? message.FileHash;
        message.IsMediaLocallyCachedOnHost = input.IsMediaLocallyCached || message.IsMediaLocallyCachedOnHost;
        // Set only when it differs, so the same batch sent again changes nothing.
        if (WhatsAppIngestPolicy.Thumbnail(input.InlineThumbnailBase64) is { } thumbnail
            && !thumbnail.AsSpan().SequenceEqual(message.Thumbnail))
        {
            message.Thumbnail = thumbnail;
        }

        message.LocationText = WhatsAppIngestPolicy.Clip(input.LocationText, WhatsAppIngestPolicy.LocationTextLength)
            ?? message.LocationText;
        if (WhatsAppIngestPolicy.Coordinates(input.Latitude, input.Longitude) is { } place)
        {
            (message.Latitude, message.Longitude) = (place.Latitude, place.Longitude);
        }

        message.PollName = WhatsAppIngestPolicy.Clip(input.PollName, WhatsAppIngestPolicy.DisplayNameLength) ?? message.PollName;
        message.EventName = WhatsAppIngestPolicy.Clip(input.EventName, WhatsAppIngestPolicy.DisplayNameLength) ?? message.EventName;
        message.ParentAlbumMessageKey = WhatsAppIngestPolicy.Clip(input.ParentAlbumMessageKey, WhatsAppIngestPolicy.AlbumKeyLength) ?? message.ParentAlbumMessageKey;
        message.QuotedStanzaId = WhatsAppIngestPolicy.Clip(input.QuotedStanzaId, WhatsAppIngestPolicy.ProviderMessageIdLength) ?? message.QuotedStanzaId;
        message.QuotedParticipantJid = WhatsAppIngestPolicy.Clip(input.QuotedParticipantJid, WhatsAppIngestPolicy.JidLength) ?? message.QuotedParticipantJid;
        message.QuotedBody = WhatsAppIngestPolicy.Clip(input.QuotedBody, WhatsAppIngestPolicy.QuotedBodyLength) ?? message.QuotedBody;
        // A list the reader leaves out (null) is one it does not know in this
        // batch, so the stored one stays; a list it sends, empty or not, replaces it.
        if (applyContent && input.FreshRegistrations is not null)
        {
            message.FreshRegistrationsJson = WhatsAppIngestPolicy.JsonList(input.FreshRegistrations, WhatsAppIngestPolicy.RegistrationsLength);
        }

        if (input.QuotedRegistrations is not null)
        {
            message.QuotedRegistrationsJson = WhatsAppIngestPolicy.JsonList(input.QuotedRegistrations, WhatsAppIngestPolicy.RegistrationsLength);
        }

        if (input.Reactions is not null)
        {
            message.ReactionsJson = input.Reactions.Count > 0
                ? JsonSerializer.Serialize(input.Reactions, ReactionJson)
                : null;
        }
        if (input.LatestEditTimestampUtc is { } edit
            && (message.LatestEditTimestampUtc is null || edit > message.LatestEditTimestampUtc))
        {
            message.LatestEditTimestampUtc = edit;
        }
        message.RevokedAtUtc = input.RevokedAtUtc ?? message.RevokedAtUtc;
    }

    private static async Task ApplyReceiptsAsync(
        PegasusDbContext context,
        List<WhatsAppReceiptInput> inputs,
        Dictionary<string, RetainedWhatsAppMessageEntity> messages,
        CancellationToken cancellationToken)
    {
        var known = inputs.Where(item => messages.ContainsKey(item.ProviderMessageId!)).ToList();
        if (known.Count == 0)
        {
            return;
        }

        var messageIds = known.Select(item => messages[item.ProviderMessageId!].Id).Distinct().ToList();
        var existing = (await context.Set<WhatsAppMessageReceiptEntity>()
                .Where(item => messageIds.Contains(item.MessageId))
                .ToListAsync(cancellationToken))
            .ToDictionary(item => (item.MessageId, item.ReceiverJid));
        foreach (var input in known)
        {
            var messageId = messages[input.ProviderMessageId!].Id;
            if (!existing.TryGetValue((messageId, input.ReceiverJid!), out var receipt))
            {
                receipt = new WhatsAppMessageReceiptEntity
                {
                    MessageId = messageId,
                    ReceiverJid = input.ReceiverJid!
                };
                context.Set<WhatsAppMessageReceiptEntity>().Add(receipt);
            }

            // A name the reader does not know in this batch leaves the one it gave before.
            receipt.ReceiverDisplayName = WhatsAppIngestPolicy.Clip(input.ReceiverDisplayName, WhatsAppIngestPolicy.DisplayNameLength)
                ?? receipt.ReceiverDisplayName;
            receipt.DeliveredAtUtc = input.DeliveredAtUtc ?? receipt.DeliveredAtUtc;
            receipt.ReadAtUtc = input.ReadAtUtc ?? receipt.ReadAtUtc;
            receipt.PlayedAtUtc = input.PlayedAtUtc ?? receipt.PlayedAtUtc;
        }
    }

    private static async Task ApplyCachedMediaAsync(
        PegasusDbContext context,
        IReadOnlyList<WhatsAppMediaCachedInput>? cached,
        CancellationToken cancellationToken)
    {
        var hashes = (cached ?? [])
            .Select(item => item.FileHash)
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Select(hash => hash!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (hashes.Count == 0)
        {
            return;
        }

        foreach (var tracked in context.ChangeTracker.Entries<RetainedWhatsAppMessageEntity>()
                     .Select(entry => entry.Entity)
                     .Where(item => item.FileHash != null
                         && hashes.Contains(item.FileHash)
                         && !item.IsMediaLocallyCachedOnHost)
                     .ToList())
        {
            tracked.IsMediaLocallyCachedOnHost = true;
        }

        var uncached = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(item => item.FileHash != null
                && hashes.Contains(item.FileHash)
                && !item.IsMediaLocallyCachedOnHost)
            .ToListAsync(cancellationToken);
        foreach (var message in uncached)
        {
            message.IsMediaLocallyCachedOnHost = true;
        }
    }

    public async Task<WhatsAppBridgeInstructions> GetInstructionsAsync(string readerId, CancellationToken cancellationToken)
    {
        readerId = WhatsAppReaderIds.Normalize(readerId);
        await using var cursorLease = mediaRequestCursor is null
            ? null
            : await mediaRequestCursor.AcquireAsync(readerId, cancellationToken);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var eligible = await EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages)
            .OrderBy(item => item.ChatJid)
            .Select(item => item.ChatJid)
            .ToListAsync(cancellationToken);
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var types = StageWhatsAppMedia.AllowedTypes;
        var linkedQuery = context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.StagedBlobKey == null
                && item.FileHash != null
                && item.IsMediaLocallyCachedOnHost
                && item.RevokedAtUtc == null
                && item.MimeType != null
                && types.Contains(item.MimeType)
                && (item.FileSize == null || item.FileSize <= StageWhatsAppMedia.MaximumBytes)
                && links.Any(link => link.MessageId == item.Id && link.UnlinkedAtUtc == null));
        var linkedPosition = cursorLease?.LinkedAfter;
        var linked = new List<(Guid Id, string ProviderMessageId, string FileHash, DateTimeOffset TimestampUtc)>();
        if (linkedPosition is { } linkedAfter)
        {
            var afterPage = await linkedQuery
                .Where(item => item.TimestampUtc > linkedAfter.TimestampUtc
                    || (item.TimestampUtc == linkedAfter.TimestampUtc
                        && item.Id.CompareTo(linkedAfter.MessageId) > 0))
                .OrderBy(item => item.TimestampUtc)
                .ThenBy(item => item.Id)
                .Take(RequestedMediaPerAnswer)
                .Select(item => new { item.Id, item.ProviderMessageId, item.FileHash, item.TimestampUtc })
                .ToListAsync(cancellationToken);
            linked.AddRange(afterPage.Select(item => (item.Id, item.ProviderMessageId, item.FileHash!, item.TimestampUtc)));
            if (linked.Count < RequestedMediaPerAnswer)
            {
                var wrapPage = await linkedQuery
                    .Where(item => item.TimestampUtc < linkedAfter.TimestampUtc
                        || (item.TimestampUtc == linkedAfter.TimestampUtc
                            && item.Id.CompareTo(linkedAfter.MessageId) <= 0))
                    .OrderBy(item => item.TimestampUtc)
                    .ThenBy(item => item.Id)
                    .Take(RequestedMediaPerAnswer - linked.Count)
                    .Select(item => new { item.Id, item.ProviderMessageId, item.FileHash, item.TimestampUtc })
                    .ToListAsync(cancellationToken);
                linked.AddRange(wrapPage.Select(item => (item.Id, item.ProviderMessageId, item.FileHash!, item.TimestampUtc)));
            }
        }
        else
        {
            var firstPage = await linkedQuery
                .OrderBy(item => item.TimestampUtc)
                .ThenBy(item => item.Id)
                .Take(RequestedMediaPerAnswer)
                .Select(item => new { item.Id, item.ProviderMessageId, item.FileHash, item.TimestampUtc })
                .ToListAsync(cancellationToken);
            linked.AddRange(firstPage.Select(item => (item.Id, item.ProviderMessageId, item.FileHash!, item.TimestampUtc)));
        }

        var linkedSelected = new List<(Guid Id, string ProviderMessageId, string FileHash, DateTimeOffset TimestampUtc)>();
        var selectedPairs = new HashSet<(string ProviderMessageId, string FileHash)>();
        var linkedReservedEndIndex = 0;
        while (linkedReservedEndIndex < linked.Count && linkedSelected.Count < RequestedLinkedMediaPerAnswer)
        {
            var item = linked[linkedReservedEndIndex++];
            if (selectedPairs.Add((item.ProviderMessageId, item.FileHash)))
            {
                linkedSelected.Add(item);
            }
        }

        var recoverySelected = new List<(Guid Id, string ProviderMessageId, string FileHash, DateTimeOffset TimestampUtc)>();
        var recoveryPosition = cursorLease?.RecoveryAfter;
        if (staging is not null)
        {
            using var recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            recoveryDeadline.CancelAfter(RecoveryProbeTimeout);
            var recoveryCapacity = RequestedMediaPerAnswer - linkedSelected.Count;
            var scan = await ScanMissingRecoveryAsync(
                context,
                staging,
                recoveryPosition,
                selectedPairs,
                recoveryCapacity,
                cancellationToken,
                recoveryDeadline.Token);
            recoverySelected = scan.Candidates;
            recoveryPosition = scan.Position;
        }

        var linkedPositionToCommit = linkedPosition;
        if (linkedSelected.Count > 0)
        {
            var lastLinked = linkedSelected[^1];
            linkedPositionToCommit = new(lastLinked.TimestampUtc, lastLinked.Id);
        }

        // If recovery exhausted its candidates or probe budget, lend unused
        // slots to the rest of the linked page. A duplicate pair is already
        // present on the wire, so passing it costs no slot.
        for (var index = linkedReservedEndIndex; index < linked.Count && linkedSelected.Count + recoverySelected.Count < RequestedMediaPerAnswer; index++)
        {
            var item = linked[index];
            if (selectedPairs.Add((item.ProviderMessageId, item.FileHash)))
            {
                linkedSelected.Add(item);
            }

            linkedPositionToCommit = new(item.TimestampUtc, item.Id);
        }

        var requested = new List<WhatsAppRequestedMedia>(linkedSelected.Count + recoverySelected.Count);
        for (var index = 0; index < Math.Max(linkedSelected.Count, recoverySelected.Count); index++)
        {
            if (index < linkedSelected.Count)
            {
                var item = linkedSelected[index];
                requested.Add(new(item.ProviderMessageId, item.FileHash));
            }
            if (index < recoverySelected.Count)
            {
                var item = recoverySelected[index];
                requested.Add(new(item.ProviderMessageId, item.FileHash));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (cursorLease is not null)
        {
            cursorLease.LinkedAfter = linkedPositionToCommit;
            cursorLease.RecoveryAfter = recoveryPosition;
        }

        return new(
            configuration.WhatsAppRetentionDays,
            eligible,
            requested);
    }

    private static async Task<List<Guid>> ListPendingClaimIdsAsync(
        PegasusDbContext context,
        Guid? after,
        Guid? before,
        int maximum,
        CancellationToken cancellationToken)
    {
        var query = context.Set<WhatsAppBurstClaimEntity>()
            .AsNoTracking()
            .Where(item => item.State == WhatsAppBurstClaimStates.Pending && item.LastAttemptedAtUtc != null);
        if (after is { } afterId)
        {
            query = query.Where(item => item.FirstMessageId.CompareTo(afterId) > 0);
        }

        if (before is { } beforeId)
        {
            query = query.Where(item => item.FirstMessageId.CompareTo(beforeId) < 0);
        }

        return await query
            .OrderBy(item => item.FirstMessageId)
            .Take(maximum)
            .Select(item => item.FirstMessageId)
            .ToListAsync(cancellationToken);
    }

    private static async Task<(
        List<(Guid Id, string ProviderMessageId, string FileHash, DateTimeOffset TimestampUtc)> Candidates,
        WhatsAppRecoveryMediaPosition? Position)> ScanMissingRecoveryAsync(
        PegasusDbContext context,
        IWhatsAppMediaStaging mediaStaging,
        WhatsAppRecoveryMediaPosition? startingPosition,
        HashSet<(string ProviderMessageId, string FileHash)> alreadySelected,
        int requestCapacity,
        CancellationToken callerCancellationToken,
        CancellationToken probeCancellationToken)
    {
        var candidates = new List<(Guid Id, string ProviderMessageId, string FileHash, DateTimeOffset TimestampUtc)>();
        var position = startingPosition;
        var visitedClaims = new HashSet<Guid>();
        var probes = 0;
        var stopped = requestCapacity <= 0;

        async Task<bool> ScanMembersAsync(
            Guid firstMessageId,
            int? afterOrdinal,
            int? throughOrdinal)
        {
            if (!visitedClaims.Contains(firstMessageId))
            {
                if (visitedClaims.Count == RecoveryClaimGroupBudget)
                {
                    stopped = true;
                    return true;
                }

                visitedClaims.Add(firstMessageId);
            }

            var memberQuery = from member in context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking()
                              join claim in context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                                  on member.FirstMessageId equals claim.FirstMessageId
                              join message in context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                                  on member.MessageId equals message.Id
                              where member.FirstMessageId == firstMessageId
                                  && claim.State == WhatsAppBurstClaimStates.Pending
                                  && claim.LastAttemptedAtUtc != null
                                  && member.MimeType != null
                                  && StageWhatsAppMedia.AllowedTypes.Contains(member.MimeType)
                              select new { member, message };
            if (afterOrdinal is { } afterMember)
            {
                memberQuery = memberQuery.Where(item => item.member.Ordinal > afterMember);
            }

            if (throughOrdinal is { } throughMember)
            {
                memberQuery = memberQuery.Where(item => item.member.Ordinal <= throughMember);
            }

            var remainingProbes = RecoveryProbeBudget - probes;
            if (remainingProbes <= 0)
            {
                stopped = true;
                return true;
            }

            List<RecoveryProbeRow> page;
            try
            {
                page = await memberQuery
                    .OrderBy(item => item.member.Ordinal)
                    .Take(remainingProbes + 1)
                    .Select(item => new RecoveryProbeRow(
                        item.member.FirstMessageId, item.member.MessageId, item.member.Ordinal,
                        item.message.ProviderMessageId, item.member.StagedBlobKey, item.message.TimestampUtc))
                    .ToListAsync(probeCancellationToken);
            }
            catch (OperationCanceledException) when (probeCancellationToken.IsCancellationRequested
                && !callerCancellationToken.IsCancellationRequested)
            {
                stopped = true;
                return true;
            }
            if (page.Count == 0)
            {
                if (throughOrdinal is null)
                {
                    position = new(firstMessageId, int.MaxValue, AtEndOfGroup: true);
                }

                return false;
            }

            var toProbe = Math.Min(remainingProbes, page.Count);
            for (var index = 0; index < toProbe; index++)
            {
                var item = page[index];
                if (probeCancellationToken.IsCancellationRequested)
                {
                    callerCancellationToken.ThrowIfCancellationRequested();
                    stopped = true;
                    return true;
                }

                bool exists;
                try
                {
                    exists = await mediaStaging.ExistsAsync(item.StagedBlobKey, probeCancellationToken);
                }
                catch (OperationCanceledException) when (callerCancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (probeCancellationToken.IsCancellationRequested)
                {
                    // A recovery-only timeout is inconclusive. Resume after
                    // this member so another group gets a turn; wrap revisits it.
                    position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                    stopped = true;
                    return true;
                }
                catch (IOException)
                {
                    position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                    stopped = true;
                    return true;
                }
                catch (UnauthorizedAccessException)
                {
                    position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                    stopped = true;
                    return true;
                }
                catch (Azure.RequestFailedException)
                {
                    // A failed presence check is inconclusive, never evidence
                    // that the reader should be asked for a missing file.
                    position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                    stopped = true;
                    return true;
                }
                catch (AggregateException exception) when (exception.Flatten().InnerExceptions.All(
                    failure => failure is IOException or UnauthorizedAccessException or Azure.RequestFailedException
                        || failure is OperationCanceledException && probeCancellationToken.IsCancellationRequested))
                {
                    callerCancellationToken.ThrowIfCancellationRequested();
                    position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                    stopped = true;
                    return true;
                }

                probes++;
                position = new(item.FirstMessageId, item.Ordinal, AtEndOfGroup: false);
                if (exists)
                {
                    continue;
                }

                // Every missing member of a claim is asked for in one answer,
                // so its set can go whole within the hour it waits; a healthy
                // sibling is never asked for. A full answer resumes after
                // this member.
                if (FileHashOf(item.StagedBlobKey) is { } frozenHash
                    && alreadySelected.Add((item.ProviderMessageId, frozenHash)))
                {
                    candidates.Add((item.MessageId, item.ProviderMessageId, frozenHash, item.TimestampUtc));
                }

                if (candidates.Count >= requestCapacity)
                {
                    stopped = true;
                    return true;
                }
            }

            if (page.Count > toProbe)
            {
                stopped = true;
                return true;
            }

            var last = page[^1];
            position = throughOrdinal is null
                ? new(last.FirstMessageId, last.Ordinal, AtEndOfGroup: true)
                : new(last.FirstMessageId, last.Ordinal, AtEndOfGroup: false);
            return false;
        }

        async Task ScanClaimRangeAsync(Guid? afterClaim, Guid? beforeClaim)
        {
            var pageAfter = afterClaim;
            while (!stopped && probes < RecoveryProbeBudget && visitedClaims.Count < RecoveryClaimGroupBudget)
            {
                var pageSize = Math.Min(RecoveryClaimPageSize, RecoveryClaimGroupBudget - visitedClaims.Count);
                List<Guid> claims;
                try
                {
                    claims = await ListPendingClaimIdsAsync(
                        context, pageAfter, beforeClaim, pageSize, probeCancellationToken);
                }
                catch (OperationCanceledException) when (probeCancellationToken.IsCancellationRequested
                    && !callerCancellationToken.IsCancellationRequested)
                {
                    stopped = true;
                    return;
                }
                if (claims.Count == 0)
                {
                    break;
                }

                foreach (var firstMessageId in claims)
                {
                    if (stopped || probes >= RecoveryProbeBudget)
                    {
                        break;
                    }

                    if (await ScanMembersAsync(firstMessageId, null, null))
                    {
                        break;
                    }
                }

                pageAfter = claims[^1];
            }
        }

        if (startingPosition is { AtEndOfGroup: false } resume)
        {
            _ = await ScanMembersAsync(resume.FirstMessageId, resume.MemberOrdinal, null);
        }

        if (!stopped && probes < RecoveryProbeBudget && visitedClaims.Count < RecoveryClaimGroupBudget)
        {
            await ScanClaimRangeAsync(startingPosition?.FirstMessageId, beforeClaim: null);
        }

        if (!stopped && probes < RecoveryProbeBudget && visitedClaims.Count < RecoveryClaimGroupBudget
            && startingPosition is { } boundary)
        {
            await ScanClaimRangeAsync(afterClaim: null, beforeClaim: boundary.FirstMessageId);
            if (!stopped && probes < RecoveryProbeBudget && !boundary.AtEndOfGroup)
            {
                _ = await ScanMembersAsync(
                    boundary.FirstMessageId,
                    afterOrdinal: null,
                    throughOrdinal: boundary.MemberOrdinal);
            }
            else if (!stopped && probes < RecoveryProbeBudget && boundary.AtEndOfGroup)
            {
                _ = await ScanMembersAsync(
                    boundary.FirstMessageId,
                    afterOrdinal: null,
                    throughOrdinal: null);
            }
        }

        return (candidates, position);
    }

    private sealed record RecoveryProbeRow(
        Guid FirstMessageId,
        Guid MessageId,
        int Ordinal,
        string ProviderMessageId,
        string StagedBlobKey,
        DateTimeOffset TimestampUtc);

    /// <summary>
    /// Whether a message that stands linked to a Case asks for its file by
    /// that: the office PC has it, Pegasus does not, and Pegasus takes it.
    /// </summary>
    internal static bool LinkAsksForFile(RetainedWhatsAppMessageEntity message) =>
        message.StagedBlobKey is null
        && message.FileHash is not null
        && message.IsMediaLocallyCachedOnHost
        && message.RevokedAtUtc is null
        && message.MimeType is { } type
        && StageWhatsAppMedia.AllowedTypes.Contains(type, StringComparer.OrdinalIgnoreCase)
        && message.FileSize is not > StageWhatsAppMedia.MaximumBytes;

    /// <summary>
    /// The chats whose files Pegasus wants: where staff set the override on,
    /// and, with no override and the setting on, where a contact link is
    /// confirmed.
    /// </summary>
    internal static IQueryable<WhatsAppChatEntity> EligibleChats(PegasusDbContext context, bool autoIngestLinkedChats) =>
        context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chat.AutoIngestImagesOverride == true
                || (chat.AutoIngestImagesOverride == null
                    && autoIngestLinkedChats
                    && context.Set<WhatsAppChatContactLinkEntity>()
                        .Any(link => link.ChatId == chat.Id && link.State == ConfirmedLinkState)));

    public async Task<WhatsAppMediaTarget?> FindMediaTargetAsync(
        string providerMessageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.ProviderMessageId == providerMessageId)
            .Select(item => new
            {
                item.Id,
                item.ChatId,
                item.StagedBlobKey,
                Linked = item.RevokedAtUtc == null
                    && context.Set<WhatsAppMessageCaseLinkEntity>()
                        .Any(link => link.MessageId == item.Id && link.UnlinkedAtUtc == null),
                item.FileHash
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
        }

        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var wanted = await EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages)
            .AnyAsync(item => item.Id == message.ChatId, cancellationToken);
        var frozenKey = await (from member in context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking()
                               join claim in context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                                   on member.FirstMessageId equals claim.FirstMessageId
                               where member.MessageId == message.Id
                                   && claim.State == WhatsAppBurstClaimStates.Pending
                                   && claim.LastAttemptedAtUtc != null
                               select member.StagedBlobKey)
            .FirstOrDefaultAsync(cancellationToken);
        return new(wanted, message.Linked, message.FileHash, FileHashOf(frozenKey), frozenKey);
    }

    private static string? FileHashOf(string? storageKey) =>
        WhatsAppMediaKeys.IsKey(storageKey)
            ? Convert.ToBase64String(Convert.FromHexString(storageKey![WhatsAppMediaKeys.Prefix.Length..]))
            : null;

    public async Task<bool> RecordStagedMediaAsync(
        string readerId,
        string providerMessageId,
        string storageKey,
        string sha256,
        long byteCount,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        string? frozenStagedBlobKey = null,
        bool validateTargetAtPublication = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var message = await context.Set<RetainedWhatsAppMessageEntity>()
                .SingleOrDefaultAsync(item => item.ProviderMessageId == providerMessageId, cancellationToken);
            if (message is null)
            {
                return false;
            }

            var ordinaryPublicationAllowed = false;
            var frozenClaimStillPending = false;
            var explicitlyCurrent = false;
            if (validateTargetAtPublication)
            {
                if (!string.Equals(WhatsAppMediaKeys.KeyOf(sha256), storageKey, StringComparison.Ordinal))
                {
                    return false;
                }

                var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
                var chatWanted = await EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages)
                    .AnyAsync(item => item.Id == message.ChatId, cancellationToken);
                var linkedToCase = message.RevokedAtUtc == null
                    && await context.Set<WhatsAppMessageCaseLinkEntity>()
                        .AnyAsync(item => item.MessageId == message.Id && item.UnlinkedAtUtc == null, cancellationToken);
                var incomingFileHash = FileHashOf(storageKey);
                explicitlyCurrent = message.FileHash is not null
                    && string.Equals(message.FileHash, incomingFileHash, StringComparison.Ordinal);
                ordinaryPublicationAllowed = (chatWanted || linkedToCase)
                    && (message.FileHash is null || explicitlyCurrent);
                frozenClaimStillPending = frozenStagedBlobKey is not null
                    && string.Equals(storageKey, frozenStagedBlobKey, StringComparison.Ordinal)
                    && await (from member in context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking()
                              join claim in context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                                  on member.FirstMessageId equals claim.FirstMessageId
                              where member.MessageId == message.Id
                                  && member.StagedBlobKey == frozenStagedBlobKey
                                  && claim.State == WhatsAppBurstClaimStates.Pending
                                  && claim.LastAttemptedAtUtc != null
                              select member.MessageId)
                        .AnyAsync(cancellationToken);
                if (!ordinaryPublicationAllowed && !frozenClaimStillPending)
                {
                    return false;
                }
                if (!explicitlyCurrent && frozenStagedBlobKey is not null && !frozenClaimStillPending
                    && message.StagedBlobKey is not null
                    && !string.Equals(message.StagedBlobKey, storageKey, StringComparison.Ordinal))
                {
                    return false;
                }
                // A second reader may PUT a previously requested frozen file
                // after the Worker has completed the claim, so the initial
                // target no longer advertises it as a pending recovery. The
                // immutable member still identifies that older file.
                if (!explicitlyCurrent && frozenStagedBlobKey is null && message.StagedBlobKey is not null
                    && !string.Equals(message.StagedBlobKey, storageKey, StringComparison.Ordinal)
                    && await context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking()
                        .AnyAsync(item => item.MessageId == message.Id && item.StagedBlobKey == storageKey, cancellationToken))
                {
                    return false;
                }
            }
            else if (frozenStagedBlobKey is not null)
            {
                frozenClaimStillPending = await (from member in context.Set<WhatsAppBurstClaimMemberEntity>()
                                                 join claim in context.Set<WhatsAppBurstClaimEntity>()
                                                     on member.FirstMessageId equals claim.FirstMessageId
                                                 where member.MessageId == message.Id
                                                     && member.StagedBlobKey == frozenStagedBlobKey
                                                     && claim.State == WhatsAppBurstClaimStates.Pending
                                                 select member.MessageId)
                    .AnyAsync(cancellationToken);
                if (!frozenClaimStillPending || storageKey != frozenStagedBlobKey)
                {
                    return false;
                }
            }

            var observation = await context.Set<WhatsAppMediaReaderObservationEntity>()
                .SingleOrDefaultAsync(item => item.MessageId == message.Id && item.ReaderId == readerId && item.Sha256 == sha256, cancellationToken);
            if (observation is null)
            {
                context.Set<WhatsAppMediaReaderObservationEntity>().Add(new WhatsAppMediaReaderObservationEntity
                {
                    MessageId = message.Id, ReaderId = readerId, Sha256 = sha256,
                    FirstSeenUtc = nowUtc, LastSeenUtc = nowUtc, PutBytes = byteCount, PutCount = 1
                });
            }
            else
            {
                observation.FirstSeenUtc = observation.FirstSeenUtc < nowUtc ? observation.FirstSeenUtc : nowUtc;
                observation.LastSeenUtc = observation.LastSeenUtc > nowUtc ? observation.LastSeenUtc : nowUtc;
                observation.PutBytes += byteCount;
                observation.PutCount++;
            }
            var updateCurrentPointer = validateTargetAtPublication
                ? ordinaryPublicationAllowed
                    && (explicitlyCurrent || frozenStagedBlobKey is null || message.StagedBlobKey is null
                        || string.Equals(message.StagedBlobKey, storageKey, StringComparison.Ordinal))
                : frozenStagedBlobKey is null;
            if (updateCurrentPointer && (message.StagedBlobKey != storageKey || message.StagedBlobSha256 != sha256))
            {
                message.StagedBlobKey = storageKey;
                message.StagedBlobSha256 = sha256;
                if (message.IntakeReceiptId is null
                    && string.Equals(message.MediaBurstKey, WhatsAppBurstIntake.AlreadyHeldKey, StringComparison.Ordinal))
                {
                    // Fresh bytes were published after the old ones were judged
                    // already held: the mark described the old file, so the
                    // message is listed again. Any other mark stays.
                    message.MediaBurstKey = null;
                }

                message.UpdatedAtUtc = nowUtc;
                message.Version++;
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException exception)
                when (attempt < 2 && (exception is DbUpdateConcurrencyException
                    || exception.GetBaseException() is SqlException { Number: 2601 or 2627 }))
            {
                // A concurrent request changed the message or observation; read both again.
            }
        }
    }

    public async Task<IAsyncDisposable> AcquireMediaLeaseAsync(string storageKey, CancellationToken cancellationToken)
    {
        if (!WhatsAppMediaKeys.IsKey(storageKey))
        {
            throw new ArgumentException("The staged WhatsApp file name is not valid.", nameof(storageKey));
        }

        return await SqlSessionAppLock.AcquireAsync(
            contextFactory, "pegasus:whatsapp:" + storageKey, "WhatsApp media lease", cancellationToken);
    }

    public async Task<bool> IsMediaReferencedAsync(string storageKey, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
                .AnyAsync(item => item.StagedBlobKey == storageKey, cancellationToken)
            || await (from member in context.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking()
                      join claim in context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                          on member.FirstMessageId equals claim.FirstMessageId
                      where member.StagedBlobKey == storageKey
                          && claim.State == WhatsAppBurstClaimStates.Pending
                      select member).AnyAsync(cancellationToken);
    }

    public async Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).WhatsAppRetentionDays;
    }

    public async Task<WhatsAppPurgeResult> PurgeExpiredAsync(
        DateTimeOffset cutoffUtc,
        int maximumMessages,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessages);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await PurgeEligibleMessages(context, cutoffUtc)
            .AsNoTracking()
            .OrderBy(item => item.TimestampUtc)
            .ThenBy(item => item.Id)
            .Take(maximumMessages)
            .Select(item => new PurgeCandidate(item.Id, item.StagedBlobKey))
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return new(0, []);
        }

        // Keep the exact key snapshot beside each ID: publication that races
        // the purge makes this row fail the compare, so it is swept later.
        var pairPredicate = SnapshotPairsPredicate(candidates);
        var deleted = await PurgeEligibleMessages(context, cutoffUtc)
            .Where(pairPredicate)
            .ExecuteDeleteAsync(cancellationToken);

        var keys = candidates
            .Select(item => item.StagedBlobKey)
            .Where(key => WhatsAppMediaKeys.IsKey(key))
            .Select(key => key!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0)
        {
            return new(deleted, []);
        }

        var stillNamed = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.StagedBlobKey != null && keys.Contains(item.StagedBlobKey))
            .Select(item => item.StagedBlobKey!)
            .Distinct()
            .ToListAsync(cancellationToken);
        // A pending burst claim can still reference an earlier staged key after
        // its message row was restaged to another hash; keep that blob until
        // recovery no longer needs the claim.
        var stillNamedByPendingClaims = await (
                from member in context.Set<WhatsAppBurstClaimMemberEntity>()
                join claim in context.Set<WhatsAppBurstClaimEntity>()
                    on member.FirstMessageId equals claim.FirstMessageId
                where claim.State == WhatsAppBurstClaimStates.Pending
                    && keys.Contains(member.StagedBlobKey)
                select member.StagedBlobKey)
            .Distinct()
            .ToListAsync(cancellationToken);
        var referenced = stillNamed.Union(stillNamedByPendingClaims, StringComparer.Ordinal);
        return new(deleted, [.. keys.Except(referenced, StringComparer.Ordinal)]);
    }

    private static IQueryable<RetainedWhatsAppMessageEntity> PurgeEligibleMessages(
        PegasusDbContext context,
        DateTimeOffset cutoffUtc) =>
        context.Set<RetainedWhatsAppMessageEntity>()
            // Old enough, or of a kind Pegasus does not keep whatever its age
            // (WhatsAppContentTypes.IsKept): one held from before the rule, or
            // an HD copy that reached Pegasus ahead of its standard copy.
            .Where(item => (item.TimestampUtc < cutoffUtc
                    || item.MessageType == WhatsAppContentTypes.Album
                    || (item.MessageType == WhatsAppContentTypes.Image
                        && item.ParentAlbumMessageKey != null
                        && context.Set<RetainedWhatsAppMessageEntity>().Any(parent =>
                            // ProviderMessageId is a binary-collated column and the parent key is not.
                            parent.ProviderMessageId
                                == EF.Functions.Collate(item.ParentAlbumMessageKey, PegasusDbContext.BinaryCollation)
                            && parent.ChatId == item.ChatId
                            && parent.MessageType == WhatsAppContentTypes.Image)))
                && item.IntakeReceiptId == null
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == item.Id)
                && !context.Set<WhatsAppBurstClaimMemberEntity>().Any(member =>
                    member.MessageId == item.Id
                    && context.Set<WhatsAppBurstClaimEntity>().Any(claim =>
                        claim.FirstMessageId == member.FirstMessageId
                        && (claim.State != WhatsAppBurstClaimStates.Skipped
                            // MemberToken is a binary-collated column and MediaBurstKey is
                            // not; SQL Server refuses to compare the two without one collation.
                            || EF.Functions.Collate(item.MediaBurstKey, PegasusDbContext.BinaryCollation)
                                == member.MemberToken))));

    private static System.Linq.Expressions.Expression<Func<RetainedWhatsAppMessageEntity, bool>>
        SnapshotPairsPredicate(IReadOnlyList<PurgeCandidate> candidates)
    {
        var item = System.Linq.Expressions.Expression.Parameter(typeof(RetainedWhatsAppMessageEntity), "item");
        System.Linq.Expressions.Expression? body = null;
        foreach (var candidate in candidates)
        {
            System.Linq.Expressions.Expression<Func<RetainedWhatsAppMessageEntity, bool>> pairPredicate =
                candidate.StagedBlobKey is null
                    ? row => row.Id == candidate.Id && row.StagedBlobKey == null
                    : row => row.Id == candidate.Id && row.StagedBlobKey == candidate.StagedBlobKey;
            var pair = new ReplaceParameterVisitor(pairPredicate.Parameters[0], item)
                .Visit(pairPredicate.Body)!;
            body = body is null ? pair : System.Linq.Expressions.Expression.OrElse(body, pair);
        }

        return System.Linq.Expressions.Expression.Lambda<Func<RetainedWhatsAppMessageEntity, bool>>(
            body ?? System.Linq.Expressions.Expression.Constant(false), item);
    }

    private sealed class ReplaceParameterVisitor(
        System.Linq.Expressions.ParameterExpression from,
        System.Linq.Expressions.ParameterExpression to) : System.Linq.Expressions.ExpressionVisitor
    {
        protected override System.Linq.Expressions.Expression VisitParameter(
            System.Linq.Expressions.ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }

    private sealed record PurgeCandidate(Guid Id, string? StagedBlobKey);

    private sealed record HeldParent(string ProviderMessageId, string MessageType, Guid ChatId);

    /// <summary>The batch's items by key, the last of two with one key winning.</summary>
    private static List<T> LastWins<T>(IReadOnlyList<T>? items, Func<T, string> key) =>
        (items ?? [])
            .GroupBy(key, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToList();
}
