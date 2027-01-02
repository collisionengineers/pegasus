using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What the Case page and the WhatsApp page read, against a real database:
/// the messages linked to a Case, the ones a contact's chats said, their
/// pages and chips, and which file may be opened.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppReadsPersistenceTests
{
    private const string ContactChat = "447700900301@s.whatsapp.net";
    private const string OtherChat = "447700900302@s.whatsapp.net";
    private const string GroupChat = "120363043077428456@g.us";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly string[] SearchMatchNames = ["A garage", "Oakwood group", "Other garage"];

    [Fact]
    public async Task ABatchWaitsForAnotherReadersBatchAndTreatsItsMessageAsStored()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var factory = Factory(database);
        await using var holder = await factory.CreateDbContextAsync();
        await using var transaction = await holder.Database.BeginReadCommittedAsync(CancellationToken.None);
        await holder.Database.AcquireExclusiveAppLockAsync(transaction, EfWhatsAppStore.IngestLockResource,
            "test lock", CancellationToken.None);
        var store = new EfWhatsAppStore(factory);
        var applying = store.ApplyBatchAsync("reader-b", Batch(
            Message("shared", GroupChat, At, "shared"), Message("new", GroupChat, At, "new")),
            WhatsAppOwnNumbers.None, At, CancellationToken.None);
        try
        {
            Assert.NotSame(applying, await Task.WhenAny(applying, Task.Delay(TimeSpan.FromMilliseconds(500))));
            var chatId = Guid.NewGuid();
            holder.Add(new WhatsAppChatEntity
            {
                Id = chatId, ChatJid = GroupChat, DisplayName = GroupChat, IsGroup = true, UpdatedAtUtc = At, Version = 1
            });
            holder.Add(new RetainedWhatsAppMessageEntity
            {
                Id = Guid.NewGuid(), ChatId = chatId, ProviderMessageId = "shared", MessageType = "chat",
                TimestampUtc = At, RetainedAtUtc = At, UpdatedAtUtc = At, Version = 1,
                TriageDisposition = EfWhatsAppStore.UndecidedDisposition
            });
            await holder.SaveChangesAsync();
            await transaction.CommitAsync();
            var result = await applying;
            Assert.Equal(1, result.AcceptedMessages);
            await using var check = await factory.CreateDbContextAsync();
            Assert.Equal(1, await check.Set<WhatsAppChatEntity>().CountAsync(item => item.ChatJid == GroupChat));
            var messages = await check.Set<RetainedWhatsAppMessageEntity>().Where(item => item.ChatId == chatId).ToListAsync();
            Assert.Equal(2, messages.Count);
            Assert.Single(messages, item => item.ProviderMessageId == "shared");
            Assert.Single(messages, item => item.ProviderMessageId == "new");
            var sharedId = messages.Single(item => item.ProviderMessageId == "shared").Id;
            Assert.True(await check.Set<WhatsAppMessageReaderObservationEntity>()
                .AnyAsync(item => item.MessageId == sharedId && item.ReaderId == "reader-b"));
        }
        finally
        {
            if (!applying.IsCompleted)
            {
                await transaction.RollbackAsync();
                await applying;
            }
        }
    }

    [Fact]
    public async Task TwoReadersApplyingOverlappingBatchesTogetherBothSucceed()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = new EfWhatsAppStore(Factory(database));
        var shared = Enumerable.Range(0, 50).Select(index => Message($"shared-{index}", GroupChat, At, "shared")).ToArray();
        var first = Batch([.. shared, Message("only-a", GroupChat, At, "a")]);
        var second = Batch([.. shared, Message("only-b", GroupChat, At, "b")]);
        var results = await Task.WhenAll(
            store.ApplyBatchAsync("reader-a", first, WhatsAppOwnNumbers.None, At, CancellationToken.None),
            store.ApplyBatchAsync("reader-b", second, WhatsAppOwnNumbers.None, At, CancellationToken.None));
        Assert.Equal(52, results.Sum(result => result.AcceptedMessages));
        await using var context = await Factory(database).CreateDbContextAsync();
        Assert.Equal(1, await context.Set<WhatsAppChatEntity>().CountAsync(item => item.ChatJid == GroupChat));
        Assert.Equal(52, await context.Set<RetainedWhatsAppMessageEntity>().CountAsync());
        Assert.Equal(102, await context.Set<WhatsAppMessageReaderObservationEntity>().CountAsync());
    }

    private static WhatsAppIngestBatch Batch(params WhatsAppMessageInput[] messages) =>
        new(Guid.NewGuid(), false, At, null, null, null, null, messages, null, null, null);

    [Fact]
    public async Task ACasesMessagesArePagedNewestFirstWithTheirChipsAndAnEndedLinkIsNotOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 51);
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first") with { FreshRegistrations = ["AB12 CDE"] },
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "third"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await LinkAsync(database, caseId, "b1", automatic: false);
        await LinkAsync(database, caseId, "a2", automatic: false, ended: true);
        var reads = new EfWhatsAppReads(Factory(database));

        Assert.Equal(2, await reads.CountForCaseAsync(caseId, CancellationToken.None));
        Assert.Equal(0, await reads.CountForCaseAsync(Guid.NewGuid(), CancellationToken.None));
        var all = await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, all.Count);
        Assert.Equal("third", all[0].Body);
        Assert.Equal("first", all[1].Body);
        Assert.Equal("Other garage", all[0].ChatName);
        Assert.Equal("A garage", all[1].ChatName);
        var chip = Assert.Single(all[1].Cases);
        Assert.Equal("QDOS31051", chip.CaseReference);
        Assert.True(chip.LinkedBySystem);
        Assert.False(Assert.Single(all[0].Cases).LinkedBySystem);
        Assert.Equal("AB12 CDE", Assert.Single(all[1].Registrations));

        var firstPage = await reads.ListForCaseAsync(caseId, new(null, null, 1), CancellationToken.None);
        var next = await reads.ListForCaseAsync(
            caseId, new(firstPage[0].TimestampUtc, firstPage[0].MessageId, 1), CancellationToken.None);
        Assert.Equal("third", Assert.Single(firstPage).Body);
        Assert.Equal("first", Assert.Single(next).Body);
        Assert.Empty(await reads.ListForCaseAsync(
            caseId, new(next[0].TimestampUtc, next[0].MessageId, 1), CancellationToken.None));
    }

    [Fact]
    public async Task MessageFiltersApplyBeforePagingAcrossChatCaseAndContact()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 61);
        var contact = await AddContactAsync(database, "Filtered contact");
        var sharedAt = At.AddMinutes(1);
        await ApplyAsync(database,
            Message("filter-in", ContactChat, At, "inbound") with { IsUnreadInChat = true },
            Message("filter-own-account", ContactChat, sharedAt, "own account") with { FromMe = true, IsUnreadInChat = true },
            Message("filter-own-number", ContactChat, sharedAt, "own number") with { IsUnreadInChat = true },
            Message("filter-read", ContactChat, At.AddMinutes(2), "read") with { FromMe = true },
            Message("filter-boundary", ContactChat, At.AddMinutes(3), "boundary") with { FromMe = true, IsUnreadInChat = true });
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsCollisionEngineersSender = 1 WHERE ProviderMessageId = N'filter-own-number'");
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        foreach (var id in new[] { "filter-in", "filter-own-account", "filter-own-number", "filter-read", "filter-boundary" })
        {
            await LinkAsync(database, caseId, id, automatic: false);
        }
        var reads = new EfWhatsAppReads(Factory(database));
        var links = new EfWhatsAppCaseActionLinks(Factory(database));
        var ownNumber = await MessageIdAsync(database, "filter-own-number");
        var inboundId = await MessageIdAsync(database, "filter-in");
        Assert.True((await links.ReadAsync(caseId, ownNumber, CancellationToken.None))!.IsOutbound);
        Assert.False((await links.ReadAsync(caseId, inboundId, CancellationToken.None))!.IsOutbound);
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var filter = new WhatsAppMessageListFilter(WhatsAppMessageDirection.Outbound, true, At.AddMinutes(3));
        var first = new WhatsAppPage(null, null, 1) { MessageFilter = filter };
        var casePage = await reads.ListForCaseAsync(caseId, first, CancellationToken.None);
        var firstRow = Assert.Single(casePage);
        var next = new WhatsAppPage(firstRow.TimestampUtc, firstRow.MessageId, 1) { MessageFilter = filter };
        var secondRow = Assert.Single(await reads.ListForCaseAsync(caseId, next, CancellationToken.None));
        Assert.NotEqual(firstRow.MessageId, secondRow.MessageId);
        Assert.True(firstRow.ProviderMessageId is "filter-own-account" or "filter-own-number");
        Assert.True(secondRow.ProviderMessageId is "filter-own-account" or "filter-own-number");
        var all = new WhatsAppPage(null, null, 10) { MessageFilter = filter };
        Assert.Equal(2, (await reads.ListThreadAsync(chatId, all, CancellationToken.None)).Count);
        Assert.Equal(2, (await reads.ListFromContactAsync(contact, WhatsAppContactFeedFilter.None, all, CancellationToken.None)).Count);
        var since = new WhatsAppContactFeedFilter(sharedAt, null, null);
        Assert.Equal(2, (await reads.ListFromContactAsync(contact, since, all, CancellationToken.None)).Count);
        var inbound = all with { MessageFilter = new(WhatsAppMessageDirection.Inbound, true, At.AddMinutes(3)) };
        Assert.Equal("filter-in", Assert.Single(await reads.ListForCaseAsync(caseId, inbound, CancellationToken.None)).ProviderMessageId);
        Assert.Equal(5, (await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None)).Count);
    }

    [Fact]
    public async Task MediaFilterMatchesHasFileAcrossScopesBeforePagingRegardlessOfKeptOrRevoked()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 62);
        var contact = await AddContactAsync(database, "Media filter contact");
        await ApplyAsync(database,
            Message("media-hash", ContactChat, At, "hash"),
            Message("media-name", ContactChat, At, "name"),
            Message("media-revoked", ContactChat, At, "revoked"),
            Message("media-missing", ContactChat, At, "missing"));
        foreach (var id in new[] { "media-hash", "media-name", "media-revoked", "media-missing" })
        {
            await LinkAsync(database, caseId, id, automatic: false);
        }
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET FileHash = REPLICATE(N'A', 64) WHERE ProviderMessageId IN (N'media-hash', N'media-revoked')");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET FileName = N'photo.jpg', StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'B', 64) WHERE ProviderMessageId = N'media-name'");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = '2031-05-06T10:31:00+00:00' WHERE ProviderMessageId = N'media-revoked'");
        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var has = new WhatsAppPage(null, null, 10) { MessageFilter = new(null, false, null, true) };
        var hasNot = has with { MessageFilter = new(null, false, null, false) };
        var omitted = has with { MessageFilter = new(null, false, null) };
        var chat = await reads.ListThreadAsync(chatId, has, CancellationToken.None);
        var cases = await reads.ListForCaseAsync(caseId, has, CancellationToken.None);
        var contacts = await reads.ListFromContactAsync(contact, WhatsAppContactFeedFilter.None, has, CancellationToken.None);
        Assert.Equal(3, chat.Count);
        Assert.Equal(3, cases.Count);
        Assert.Equal(3, contacts.Count);
        Assert.All(chat, row => Assert.True(row.Message.HasFile));
        Assert.Contains(chat, row => row.Message.ProviderMessageId == "media-hash" && !row.Message.FileKept);
        Assert.Contains(chat, row => row.Message.ProviderMessageId == "media-name" && row.Message.FileKept);
        Assert.Contains(chat, row => row.Message.ProviderMessageId == "media-revoked" && row.Message.Revoked);
        Assert.Equal("media-missing", Assert.Single(await reads.ListThreadAsync(chatId, hasNot, CancellationToken.None)).Message.ProviderMessageId);
        Assert.Equal("media-missing", Assert.Single(await reads.ListForCaseAsync(caseId, hasNot, CancellationToken.None)).ProviderMessageId);
        Assert.Equal("media-missing", Assert.Single(await reads.ListFromContactAsync(contact, WhatsAppContactFeedFilter.None, hasNot, CancellationToken.None)).ProviderMessageId);
        Assert.Equal(4, (await reads.ListForCaseAsync(caseId, omitted, CancellationToken.None)).Count);
        var first = Assert.Single(await reads.ListForCaseAsync(caseId, has with { Take = 1 }, CancellationToken.None));
        var next = new WhatsAppPage(first.TimestampUtc, first.MessageId, 2) { MessageFilter = has.MessageFilter };
        var rest = await reads.ListForCaseAsync(caseId, next, CancellationToken.None);
        Assert.Equal(2, rest.Count);
        Assert.DoesNotContain(rest, row => row.MessageId == first.MessageId);
    }

    [Fact]
    public async Task ExactCaseTargetIsNotLostAmongSearchMatches()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var target = await SeedCaseAsync(database, 41);
        var decoys = new List<Guid>();
        for (var sequence = 100; sequence < 112; sequence++)
        {
            decoys.Add(await SeedCaseAsync(database, sequence));
        }
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var caseId in decoys.Append(target))
            {
                context.Add(new CaseWorkflowEntity { CaseId = caseId, State = "NotReady", ConcurrencyToken = Guid.NewGuid() });
            }
            foreach (var caseId in decoys)
            {
                var snapshot = new CaseDataSnapshotEntity
                {
                    WorkId = caseId, CompletenessPolicyKey = "test", CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = true, AcceptedAtUtc = At
                };
                snapshot.Fields.Add(new CaseDataFieldEntity
                {
                    WorkId = caseId, FieldName = CaseDataFieldNames.ClaimNumber,
                    ValueKind = CaseDataCodes.Fact, ValueType = CaseDataCodes.Text,
                    Value = $"QDOS31041-{caseId:N}", SourceKind = CaseDataCodes.VehicleLookup,
                    SourceIdentity = "search-fixture", SourceLabel = "search fixture", PolicyKey = "test", PolicyVersion = 1
                });
                context.Add(snapshot);
            }
            await context.SaveChangesAsync();
        }
        var search = new EfCaseQueryStore(Factory(database), TimeProvider.System);
        var firstPage = await search.SearchAsync(
            new SearchCasesQuery(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
                new CaseSearchFilters(Query: "QDOS31041"), PageSize: 10, Order: CaseSearchOrder.ReferenceDesc),
            CancellationToken.None);
        Assert.Equal(10, firstPage.Items.Count);
        Assert.True(firstPage.HasNextPage);
        Assert.DoesNotContain(firstPage.Items, item => item.CaseId == target);
        var reads = new EfWhatsAppReads(Factory(database));
        var match = await reads.FindCaseByReferenceAsync("QDOS31041", CancellationToken.None);
        Assert.NotNull(match);
        Assert.Equal(target, match.CaseId);
        Assert.Null(await reads.FindCaseByReferenceAsync("QDOS3104", CancellationToken.None));
    }

    [Fact]
    public async Task AContactsFeedHoldsEveryMessageOfItsConfirmedChatsAndOnlyThose()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 52);
        var confirmed = await AddContactAsync(database, "Oakwood Repairs");
        var dismissed = await AddContactAsync(database, "Elsewhere Ltd");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "first"),
            Message("a2", ContactChat, At.AddMinutes(1), "second"),
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere"));
        await ConfirmChatAsync(database, ContactChat, confirmed, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, dismissed, WhatsAppLinkStates.Dismissed);
        await LinkAsync(database, caseId, "a1", automatic: false);
        var reads = new EfWhatsAppReads(Factory(database));

        var feed = await reads.ListFromContactAsync(confirmed, WhatsAppContactFeedFilter.None, new(null, null, 10), CancellationToken.None);

        Assert.Equal(2, feed.Count);
        Assert.Equal("second", feed[0].Body);
        Assert.Equal("first", feed[1].Body);
        Assert.Empty(feed[0].Cases);
        Assert.Single(feed[1].Cases);
        Assert.Empty(await reads.ListFromContactAsync(dismissed, WhatsAppContactFeedFilter.None, new(null, null, 10), CancellationToken.None));
    }

    [Fact]
    public async Task AContactsChatsAreItsConfirmedThenItsSuggestedOnesAndAreFoundByName()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("a1", ContactChat, At, "oakwood in a message"));
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        var other = await AddContactAsync(database, "Elsewhere Ltd");
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Name, "name=OAKWOOD");
        await ConfirmChatAsync(database, OtherChat, contact, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Phone, "phone=447700900302");
        await ConfirmChatAsync(database, GroupChat, contact, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, ContactChat, other, WhatsAppLinkStates.Dismissed);
        var reads = new EfWhatsAppReads(Factory(database));

        var chats = await reads.ListContactChatsAsync(contact, CancellationToken.None);

        Assert.Equal(3, chats.Count);
        Assert.Equal("Oakwood group", chats[0].Name);
        Assert.True(chats[0].IsGroup);
        Assert.Equal(WhatsAppLinkStates.Confirmed, chats[0].State);
        Assert.Equal("Other garage", chats[1].Name);
        Assert.Equal("phone=447700900302", chats[1].EvidenceSummary);
        Assert.Equal(1, chats[1].LinkVersion);
        Assert.Equal("A garage", chats[2].Name);
        Assert.Empty(await reads.ListContactChatsAsync(other, CancellationToken.None));

        // By chat name alone, without the confirmed chat, each with its link when it has one.
        Assert.Empty(await reads.FindChatsForContactAsync(contact, "oakwood", CancellationToken.None));
        Assert.Equal(2, (await reads.FindChatsForContactAsync(contact, "garage", CancellationToken.None)).Count);
        var dismissed = Assert.Single(await reads.FindChatsForContactAsync(other, "a garage", CancellationToken.None));
        Assert.Equal(WhatsAppLinkStates.Dismissed, dismissed.State);
        Assert.Equal(1, dismissed.LinkVersion);
        var unlinked = Assert.Single(await reads.FindChatsForContactAsync(other, "Oakwood", CancellationToken.None));
        Assert.Null(unlinked.State);
        Assert.Null(unlinked.LinkVersion);

        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = {WhatsAppAuditCategories.Private} WHERE ChatJid = {GroupChat}");
        }

        Assert.Empty(await reads.FindChatsForContactAsync(other, "Oakwood", CancellationToken.None));

        var counts = await reads.CountConfirmedChatsAsync([contact, other], CancellationToken.None);
        Assert.Equal(1, Assert.Single(counts).Value);
        Assert.Equal(1, counts[contact]);
    }

    [Fact]
    public async Task OnlyAKeptFileOfAMessageThatIsNotRevokedCanBeOpened()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("kept", ContactChat, At, null) with { MessageType = "image", FileHash = new string('A', 64), MimeType = "image/jpeg", FileName = "plate.jpg" },
            Message("not-kept", ContactChat, At.AddMinutes(1), null) with { MessageType = "image", FileHash = new string('B', 64) },
            Message("revoked", ContactChat, At.AddMinutes(2), null) with { MessageType = "image", FileHash = new string('C', 64), RevokedAtUtc = At.AddMinutes(3) });
        var store = new EfWhatsAppStore(Factory(database));
        await store.RecordStagedMediaAsync("default", "kept", WhatsAppMediaKeys.KeyOf(new string('A', 64)), new string('A', 64), 1, At, CancellationToken.None);
        await store.RecordStagedMediaAsync("default", "revoked", WhatsAppMediaKeys.KeyOf(new string('C', 64)), new string('C', 64), 1, At, CancellationToken.None);
        var reads = new EfWhatsAppReads(Factory(database));

        var reference = await reads.FindMediaAsync(await MessageIdAsync(database, "kept"), CancellationToken.None);

        Assert.Equal("image/jpeg", reference!.MimeType);
        Assert.Equal("plate.jpg", reference.FileName);
        Assert.Equal(WhatsAppMediaKeys.KeyOf(new string('A', 64)), reference.StorageKey);
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "not-kept"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(await MessageIdAsync(database, "revoked"), CancellationToken.None));
        Assert.Null(await reads.FindMediaAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task TheChatListIsFilteredByScopeAndSearchAndCarriesCountsLastMessageAndContacts()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 53);
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "the plate is AB12 CDE"),
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere") with { FromMe = true },
            Message("b2", OtherChat, At.AddMinutes(3), "and again"),
            Message("g1", GroupChat, At.AddMinutes(4), "group words"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await ConfirmChatAsync(database, OtherChat, contact, WhatsAppLinkStates.Suggested);
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<IReadOnlyList<WhatsAppChatRow>> Chats(WhatsAppChatScope scope, string? search = null) =>
            (await reads.ListChatsAsync(new WhatsAppChatQuery(scope, search, 0, 50), CancellationToken.None)).Chats;

        Assert.Equal(3, (await Chats(WhatsAppChatScope.All)).Count);
        Assert.Equal("Oakwood group", Assert.Single(await Chats(WhatsAppChatScope.Groups)).Name);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.Direct)).Count);
        var suggested = Assert.Single(await Chats(WhatsAppChatScope.SuggestedLinks));
        Assert.Equal("Other garage", suggested.Name);
        var chip = Assert.Single(suggested.Contacts);
        Assert.Equal("Oakwood Repairs", chip.ContactName);
        Assert.Equal(WhatsAppLinkStates.Suggested, chip.State);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.NeedsCase)).Count);
        Assert.Equal("A garage", Assert.Single(await Chats(WhatsAppChatScope.All, "AB12")).Name);
        Assert.Equal(2, (await Chats(WhatsAppChatScope.All, "garage")).Count);

        var other = Assert.Single(await Chats(WhatsAppChatScope.All, "elsewhere"));
        Assert.Equal(2, other.MessageCount);
        Assert.Equal(2, other.NeedsCaseCount);
        Assert.Equal("and again", other.LastMessageText);
        Assert.False(other.LastMessageFromMe);
        Assert.Equal(At.AddMinutes(3), other.LastMessageAtUtc);
        var linked = Assert.Single(await Chats(WhatsAppChatScope.All, "AB12"));
        Assert.Equal(1, linked.MessageCount);
        Assert.Equal(0, linked.NeedsCaseCount);
        var skipped = await reads.ListChatsAsync(new(WhatsAppChatScope.All, null, 2, 50), CancellationToken.None);
        Assert.Single(skipped.Chats);
        Assert.Equal(3, skipped.Total);
    }

    [Fact]
    public async Task EachChatsLastMessageIsReadByOneSeekAndTheChatCountAnswersThePagesTotalWithoutAPage()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 53);
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "the plate is AB12 CDE"),
            Message("a2", ContactChat, At.AddMinutes(1), "and its number") with { FromMe = true },
            Message("b1", OtherChat, At.AddMinutes(2), "elsewhere"));
        await LinkAsync(database, caseId, "a1", automatic: true);
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET UnreadCount = 2 WHERE ChatJid = N'{ContactChat}'");
        var counter = new SqlStatementCounter();
        var reads = new EfWhatsAppReads(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString)
                .AddInterceptors(counter).Options));

        var page = await reads.ListChatsAsync(new(WhatsAppChatScope.All, null, 0, 50), CancellationToken.None);
        var chatPage = Assert.Single(counter.Statements, sql =>
            sql.Contains("[WhatsAppChats]", StringComparison.Ordinal)
            && sql.Contains("[RetainedWhatsAppMessages]", StringComparison.Ordinal)
            && sql.Contains("COUNT(*)", StringComparison.Ordinal));
        // Each listed chat's last message is a top-1 seek on the chat's messages: no statement ranks them.
        Assert.DoesNotContain("ROW_NUMBER", chatPage, StringComparison.Ordinal);
        var contact = page.Chats.Single(chat => chat.Name == "A garage");
        Assert.Equal("and its number", contact.LastMessageText);
        Assert.True(contact.LastMessageFromMe);
        Assert.Equal(At.AddMinutes(1), contact.LastMessageAtUtc);
        // A chat with no message reads no last message, not a false one.
        var silent = page.Chats.Single(chat => chat.Name == "Oakwood group");
        Assert.Null(silent.LastMessageText);
        Assert.Null(silent.LastMessageFromMe);
        Assert.Null(silent.LastMessageAtUtc);

        // The count answers what the page's total answers, in one statement that reads no page.
        foreach (var scope in new[] { WhatsAppChatScope.All, WhatsAppChatScope.Unread, WhatsAppChatScope.NeedsCase })
        {
            counter.Reset();
            var count = await reads.CountChatsAsync(new(scope, null, 0, 1), CancellationToken.None);
            var countStatement = Assert.Single(counter.Statements);
            Assert.Contains("COUNT(*)", countStatement, StringComparison.Ordinal);
            Assert.DoesNotContain("OFFSET", countStatement, StringComparison.Ordinal);
            Assert.Equal((await reads.ListChatsAsync(new(scope, null, 0, 50), CancellationToken.None)).Total, count);
        }

        counter.Reset();
        Assert.Equal(1, await reads.CountChatsAsync(new(WhatsAppChatScope.Unread, null, 0, 1), CancellationToken.None));
        var unread = Assert.Single(counter.Statements);
        Assert.Contains("[UnreadCount] <> 0", unread, StringComparison.Ordinal);
        Assert.DoesNotContain("[RetainedWhatsAppMessages]", unread, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheOverviewCountsPicturesAndLinkedMessagesInOfficeDays()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        // Office days in summer time: today began at 23:00 UTC on 5 May, the seven days on 29 April.
        var todayStart = new DateTimeOffset(2031, 5, 5, 23, 0, 0, TimeSpan.Zero);
        var periodStart = new DateTimeOffset(2031, 4, 29, 23, 0, 0, TimeSpan.Zero);
        static WhatsAppMessageInput Picture(string id, string chat, DateTimeOffset at) =>
            Message(id, chat, at, null) with { MessageType = "image", MimeType = "image/jpeg", FileName = id + ".jpg" };
        await ApplyAsync(
            database,
            Picture("too-old", ContactChat, periodStart.AddSeconds(-1)),
            Picture("first-day", ContactChat, periodStart),
            Picture("yesterday", ContactChat, todayStart.AddSeconds(-30)),
            Picture("midnight", ContactChat, todayStart),
            Picture("ours", ContactChat, todayStart.AddMinutes(1)) with { FromMe = true },
            Picture("sticker", ContactChat, todayStart.AddMinutes(2)) with { MessageType = "sticker" },
            Picture("deleted", ContactChat, todayStart.AddMinutes(3)) with { RevokedAtUtc = At },
            Picture("set-1", OtherChat, At),
            Picture("set-2", OtherChat, At.AddSeconds(30)),
            Picture("set-3", OtherChat, At.AddSeconds(60)),
            Message("words", OtherChat, At.AddSeconds(70), "and one more"),
            Picture("after-words", OtherChat, At.AddSeconds(80)),
            Picture("private", GroupChat, At));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{GroupChat}'");

        var caseA = await SeedCaseAsync(database, 61);
        var caseB = await SeedCaseAsync(database, 62);
        foreach (var id in new[] { "set-1", "set-2", "set-3", "too-old", "first-day", "yesterday", "private" })
        {
            await LinkAsync(database, caseA, id, automatic: false);
        }

        await LinkAsync(database, caseB, "too-old", automatic: true);
        await LinkAsync(database, caseB, "words", automatic: true);
        await LinkAsync(database, caseB, "midnight", automatic: false, ended: true);
        await LinkedAtAsync(database, "first-day", todayStart.AddSeconds(-1));
        await LinkedAtAsync(database, "yesterday", periodStart.AddSeconds(-1));

        var chats = new ReadWhatsAppChats(new EfWhatsAppReads(Factory(database)));
        var overview = await chats.OverviewAsync(ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), At, CancellationToken.None);

        Assert.True(overview.HasChats);
        Assert.Equal(new WhatsAppOverviewFigure(5, 7), overview.PicturesReceived);
        // "too-old" was linked today, to two Cases, and counts once.
        Assert.Equal(new WhatsAppOverviewFigure(5, 6), overview.MessagesLinked);
        Assert.Equal(
            "after-words | set-1 set-2 set-3 | midnight | yesterday | first-day",
            string.Join(" | ", overview.LatestPictures.Select(set =>
                string.Join(' ', set.Pictures.Select(picture => picture.ProviderMessageId)))));
        Assert.Equal(
            ["QDOS31061 set-1 3 3", "QDOS31061 too-old 2 1", "QDOS31062 too-old 1 1", "QDOS31062 words 1 1"],
            overview.LatestLinked
                .Select(row => $"{row.CaseReference} {row.Latest.ProviderMessageId} {row.Messages} {row.LatestPictures}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ALinkedRowShowsTheWholeSetOfPicturesWhenEachWasLinkedAtItsOwnTime()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        static WhatsAppMessageInput Picture(string id, DateTimeOffset at, string chat = ContactChat) =>
            Message(id, chat, at, null) with { MessageType = "image", MimeType = "image/jpeg", FileName = id + ".jpg" };
        await ApplyAsync(
            database,
            Message("before", ContactChat, At.AddSeconds(-10), "the car"),
            Picture("set-1", At),
            Picture("set-2", At.AddSeconds(5)),
            Picture("set-3", At.AddSeconds(10)),
            Message("elsewhere", OtherChat, At, "another chat"),
            Picture("part-1", At, GroupChat),
            Picture("part-2", At.AddSeconds(5), GroupChat));
        var caseId = await SeedCaseAsync(database, 63);
        foreach (var id in new[] { "before", "set-1", "set-2", "set-3", "elsewhere", "part-2" })
        {
            await LinkAsync(database, caseId, id, automatic: true);
        }

        // One picture was linked before the seven days, one a minute before the last.
        await LinkedAtAsync(database, "set-1", At.AddDays(-8));
        await LinkedAtAsync(database, "set-2", At.AddMinutes(1));
        await LinkedAtAsync(database, "set-3", At.AddMinutes(2));
        // Only the second of these two pictures is linked, so they are two sets, not one.
        await LinkedAtAsync(database, "part-2", At.AddMinutes(3));

        var chats = new ReadWhatsAppChats(new EfWhatsAppReads(Factory(database)));
        var overview = await chats.OverviewAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), At, CancellationToken.None);

        Assert.Equal(
            "part-2: pictures 1, linked 1 | set-1: pictures 3, linked 3 | elsewhere: pictures 1, linked 1",
            string.Join(" | ", overview.LatestLinked.Select(row =>
                $"{row.Latest.ProviderMessageId}: pictures {row.LatestPictures}, linked {row.Messages}")));
    }

    [Fact]
    public async Task ALongRunOfPicturesIsCutFromTheOldestOfTheCappedRead()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        // One picture more than twelve full sets hold: the first is counted, not read.
        const int read = WhatsAppOverview.MaximumPictureSets * WhatsAppPictureSets.MaximumPictures;
        await ApplyAsync(
            database,
            [
                .. Enumerable.Range(1, read + 1).Select(number =>
                    Message($"run-{number}", ContactChat, At.AddSeconds(number), null) with
                    {
                        MessageType = "image",
                        MimeType = "image/jpeg",
                        FileName = $"run-{number}.jpg"
                    })
            ]);

        var chats = new ReadWhatsAppChats(new EfWhatsAppReads(Factory(database)));
        var overview = await chats.OverviewAsync(
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), At, CancellationToken.None);

        Assert.Equal(read + 1, overview.PicturesReceived.Period);
        Assert.Equal(WhatsAppOverview.MaximumPictureSets, overview.LatestPictures.Count);
        Assert.All(overview.LatestPictures, set => Assert.Equal(WhatsAppPictureSets.MaximumPictures, set.Pictures.Count));
        Assert.Equal("run-222", overview.LatestPictures[0].Pictures[0].ProviderMessageId);
        Assert.Equal("run-2", overview.LatestPictures[^1].Pictures[0].ProviderMessageId);
    }

    [Fact]
    public async Task TheChatListIsSearchedByPhoneByRegistrationAndByContactName()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var suggested = await AddContactAsync(database, "Brindle Autos");
        var dismissed = await AddContactAsync(database, "Quarry Motors");
        const string lidJid = "112233445566778@lid";
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "here it is") with { FreshRegistrations = ["AB12 CDE"] },
            Message("b1", OtherChat, At.AddMinutes(1), "which one") with { QuotedRegistrations = ["XY34FGH"] });
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                [new WhatsAppIdentityInput(lidJid, null, "447700900355", null, null, null, false)],
                [new WhatsAppChatInput(ContactChat, "A garage", false, "447700900301", null, null, null, null, false, At, 0, 0, null, false, false)],
                [
                    new WhatsAppRosterInput(
                        GroupChat,
                        true,
                        [
                            new WhatsAppParticipantInput("447700900333@s.whatsapp.net", "Member", "447700900333", false, false),
                            new WhatsAppParticipantInput(lidJid, "Lid member", null, false, false)
                        ])
                ],
                null, null, null, null),
            WhatsAppOwnNumbers.None, At, CancellationToken.None);
        await ConfirmChatAsync(database, OtherChat, suggested, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, OtherChat, dismissed, WhatsAppLinkStates.Dismissed);
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Names(string search) =>
            [.. (await reads.ListChatsAsync(new WhatsAppChatQuery(WhatsAppChatScope.All, search, 0, 50), CancellationToken.None))
                .Chats.Select(chat => chat.Name)];

        foreach (var phone in new[] { "447700900301", "+44 7700 900301", "07700 900 301", "0044 7700-900301", "900301" })
        {
            Assert.Equal("A garage", Assert.Single(await Names(phone)));
        }

        Assert.Equal("Oakwood group", Assert.Single(await Names("07700 900333")));
        Assert.Equal("Oakwood group", Assert.Single(await Names("07700 900355")));
        Assert.Empty(await Names("07700 900399"));
        Assert.Equal("A garage", Assert.Single(await Names("ab12cde")));
        Assert.Equal("A garage", Assert.Single(await Names("AB12-CDE")));
        Assert.Equal("Other garage", Assert.Single(await Names("XY34 FGH")));
        Assert.Equal("Other garage", Assert.Single(await Names("brindle")));
        Assert.Empty(await Names("Quarry"));
    }

    [Fact]
    public async Task ChatSearchReadsMatchingMessagesOnceAndKeepsTheResultOrderAndPages()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database,
            Message("body", ContactChat, At, "needle in the text"),
            Message("caption", OtherChat, At.AddMinutes(1), null) with { Caption = "needle in the caption" },
            Message("file", GroupChat, At.AddMinutes(2), null) with { FileName = "needle.jpg" },
            Message("second-hit", ContactChat, At.AddMinutes(3), "another needle"));
        var counter = new SqlStatementCounter();
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString)
                .AddInterceptors(counter).Options);
        var reads = new EfWhatsAppReads(factory);

        var all = await reads.ListChatsAsync(new(WhatsAppChatScope.All, "needle", 0, 50), CancellationToken.None);
        Assert.Equal(3, all.Total);
        Assert.Equal(SearchMatchNames,
            all.Chats.Select(chat => chat.Name).OrderBy(name => name));
        var searchRead = Assert.Single(counter.Statements, sql =>
            sql.Contains("[RetainedWhatsAppMessages]", StringComparison.Ordinal)
            && sql.Contains("[Body]", StringComparison.Ordinal)
            && sql.Contains("[Caption]", StringComparison.Ordinal)
            && sql.Contains("[FreshRegistrationsJson]", StringComparison.Ordinal));
        Assert.Contains("DISTINCT", searchRead, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("[WhatsAppChats]", searchRead, StringComparison.Ordinal);
        // A single JSON parameter keeps the SQL shape fixed for both rare and
        // common words, including lists longer than SQL Server's parameter limit.
        var chatReads = counter.Statements.Where(sql =>
            sql.Contains("[WhatsAppChats]", StringComparison.Ordinal)
            && sql.Contains("OPENJSON", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, chatReads.Length);

        var page = await reads.ListChatsAsync(new(WhatsAppChatScope.All, "needle", 1, 1), CancellationToken.None);
        Assert.Equal(3, page.Total);
        Assert.Equal(all.Chats[1].ChatId, Assert.Single(page.Chats).ChatId);
    }

    [Fact]
    public async Task AThreadHoldsItsHeaderItsMessagesAndTheReceiptsOfWhatWeSentAndSearchFindsTextAcrossChats()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("sent", OtherChat, At, "we sent this") with { FromMe = true },
            Message("said", OtherChat, At.AddMinutes(1), "they said the plate") with { QuotedStanzaId = "sent" },
            Message("elsewhere", ContactChat, At.AddMinutes(2), "another plate"));
        var sentId = await MessageIdAsync(database, "sent");
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new WhatsAppMessageReceiptEntity
            {
                MessageId = sentId, ReceiverJid = "447700900302@s.whatsapp.net", ReceiverDisplayName = "Other garage",
                DeliveredAtUtc = At.AddSeconds(5), ReadAtUtc = At.AddSeconds(30)
            });
            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");

        var header = await reads.ReadChatAsync(chatId, CancellationToken.None);
        Assert.Equal("Other garage", header!.Chat.Name);
        Assert.Equal(2, header.Chat.MessageCount);
        Assert.Null(await reads.ReadChatAsync(Guid.NewGuid(), CancellationToken.None));

        var thread = await reads.ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None);
        Assert.Equal(2, thread.Count);
        Assert.Equal("they said the plate", thread[0].Message.Body);
        Assert.Equal("sent", thread[0].Message.QuotedStanzaId);
        Assert.Empty(thread[0].Receipts);
        var receipt = Assert.Single(thread[1].Receipts);
        Assert.Equal("Other garage", receipt.ReceiverName);
        Assert.Equal(At.AddSeconds(30), receipt.ReadAtUtc);
        Assert.Null(receipt.PlayedAtUtc);

        var found = await reads.SearchMessagesAsync("plate", new(null, null, 10), CancellationToken.None);
        Assert.Equal(2, found.Count);
        Assert.Equal("another plate", found[0].Body);
        Assert.Equal("they said the plate", found[1].Body);
    }

    [Fact]
    public async Task APagesDetailsHoldTheReceiptsOfWhatWasSentAndEachChatsConfirmedContactsOnly()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var repairer = await AddContactAsync(database, "Oakwood Repairs");
        var suggested = await AddContactAsync(database, "Elsewhere Ltd");
        await ApplyAsync(
            database,
            Message("sent", ContactChat, At, "we sent this") with { FromMe = true },
            Message("said", ContactChat, At.AddMinutes(1), "they answered"),
            Message("other", OtherChat, At.AddMinutes(2), "elsewhere"));
        var sentId = await MessageIdAsync(database, "sent");
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new WhatsAppMessageReceiptEntity
            {
                MessageId = sentId, ReceiverJid = "447700900302@s.whatsapp.net", ReceiverDisplayName = "Other garage",
                DeliveredAtUtc = At.AddSeconds(5), ReadAtUtc = At.AddSeconds(30)
            });
            await context.SaveChangesAsync();
        }

        // A confirmed link is the chat's contact; a suggestion is not.
        await ConfirmChatAsync(database, ContactChat, repairer, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, suggested, WhatsAppLinkStates.Suggested);
        var reads = new EfWhatsAppReads(Factory(database));
        var contactChat = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var otherChat = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");
        IReadOnlyList<WhatsAppMessageRow> page =
        [
            .. (await reads.ListThreadAsync(contactChat, new(null, null, 10), CancellationToken.None)).Select(item => item.Message),
            .. (await reads.ListThreadAsync(otherChat, new(null, null, 10), CancellationToken.None)).Select(item => item.Message)
        ];

        var details = await reads.ReadPageDetailsAsync(page, CancellationToken.None);

        var receipts = Assert.Single(details.Receipts);
        Assert.Equal(sentId, receipts.Key);
        var receipt = Assert.Single(receipts.Value);
        Assert.Equal("Other garage", receipt.ReceiverName);
        Assert.Equal(At.AddSeconds(5), receipt.DeliveredAtUtc);
        Assert.Equal(At.AddSeconds(30), receipt.ReadAtUtc);
        var contacts = Assert.Single(details.ChatContacts);
        Assert.Equal(contactChat, contacts.Key);
        var chip = Assert.Single(contacts.Value);
        Assert.Equal(repairer, chip.OrganizationId);
        Assert.Equal("repairer", chip.ContactRole);
        Assert.Equal(WhatsAppLinkStates.Confirmed, chip.State);

        var empty = await reads.ReadPageDetailsAsync([], CancellationToken.None);
        Assert.Empty(empty.Receipts);
        Assert.Empty(empty.ChatContacts);
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => reads.ReadPageDetailsAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task TheChatListCanBeNarrowedToUnreadByTheContactItHasAndByCategoryAndCountsAllThatMatch()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var repairer = await AddContactAsync(database, "Oakwood Repairs");
        var source = await AddContactAsync(database, "Claims Co", "claim_source");
        var suggestedOnly = await AddContactAsync(database, "Maybe Ltd");
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "one"),
            Message("b1", OtherChat, At.AddMinutes(1), "two"),
            Message("g1", GroupChat, At.AddMinutes(2), "three"));
        await ConfirmChatAsync(database, ContactChat, repairer, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, suggestedOnly, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, GroupChat, source, WhatsAppLinkStates.Confirmed);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE WhatsAppChats SET UnreadCount = 4 WHERE ChatJid = {OtherChat}");
            await context.Database.ExecuteSqlAsync(
                $"UPDATE WhatsAppChats SET AuditSeedCategory = N'Business' WHERE ChatJid = {GroupChat}");
        }

        var reads = new EfWhatsAppReads(Factory(database));

        async Task<WhatsAppChatPage> Page(WhatsAppChatScope scope, WhatsAppContactFilter contact, string? category = null, int take = 50) =>
            await reads.ListChatsAsync(new WhatsAppChatQuery(scope, null, 0, take, contact, category), CancellationToken.None);

        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.Unread, WhatsAppContactFilter.Any)).Chats).Name);
        Assert.Equal("A garage", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Repairer)).Chats).Name);
        Assert.Equal("Oakwood group", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.ClaimSource)).Chats).Name);
        Assert.Empty((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Principal)).Chats);
        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Suggested)).Chats).Name);
        Assert.Empty((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.NoContact)).Chats);
        Assert.Equal("Oakwood group", Assert.Single((await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Any, "Business")).Chats).Name);
        var firstOfThree = await Page(WhatsAppChatScope.All, WhatsAppContactFilter.Any, take: 1);
        Assert.Single(firstOfThree.Chats);
        Assert.Equal(3, firstOfThree.Total);

        // A chat marked unread on the office PC reads -1.
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET UnreadCount = -1 WHERE ChatJid = N'{OtherChat}'");
        Assert.Equal("Other garage", Assert.Single((await Page(WhatsAppChatScope.Unread, WhatsAppContactFilter.Any)).Chats).Name);
    }

    [Fact]
    public async Task SuggestedLinksAreListedOneRowPerSuggestionStrongestEvidenceFirstWithStablePagingAcrossTies()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("a1", ContactChat, At, "hello"));
        const string privateChatJid = "447700900309@s.whatsapp.net";
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(privateChatJid, "Private chat", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null, null, null, null, null),
            WhatsAppOwnNumbers.None, At, CancellationToken.None);
        await database.ExecuteAsync(
            $"UPDATE WhatsAppChats SET AuditSeedCategory = N'{WhatsAppAuditCategories.Private}' WHERE ChatJid = N'{privateChatJid}'");

        var existingRepairer = await AddContactAsync(database, "Existing Repairer", "repairer");
        var phoneClaimSource = await AddContactAsync(database, "Phone Claim Source", "claim_source");
        var conflictRepairer = await AddContactAsync(database, "Conflict Repairer", "repairer");
        var verifiedRepairer = await AddContactAsync(database, "Verified Direct Repairer", "repairer");
        var sharedRepairer = await AddContactAsync(database, "Shared Repairer", "repairer");
        var dismissedCo = await AddContactAsync(database, "Dismissed Co", "claim_source");
        var auditContactCo = await AddContactAsync(database, "Audit Contact Co", "claim_source");
        var auditMailCo = await AddContactAsync(database, "Audit Mail Co", "claim_source");
        var auditMsgCo = await AddContactAsync(database, "Audit Msg Co", "claim_source");
        var auditNameCo = await AddContactAsync(database, "Audit Name Co", "claim_source");
        var privateContact = await AddContactAsync(database, "Private Contact", "repairer");

        // A garage is confirmed to Existing Repairer and has two suggestions: one of another type (phone) and one of the same type (name).
        await ConfirmChatAsync(database, ContactChat, existingRepairer, WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, ContactChat, phoneClaimSource, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Phone, "phone=447700900301");
        await ConfirmChatAsync(database, ContactChat, conflictRepairer, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Name, "name=AGARAGE");
        await ConfirmChatAsync(database, OtherChat, verifiedRepairer, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.VerifiedBusinessName, "verified_business_name=VERIFIEDDIRECTREPAIRER");
        await ConfirmChatAsync(database, GroupChat, sharedRepairer, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.SharedMembers, "shared_members=3");
        await ConfirmChatAsync(database, GroupChat, dismissedCo, WhatsAppLinkStates.Dismissed, WhatsAppLinkEvidence.Phone, "phone=447700900399");
        await ConfirmChatAsync(database, OtherChat, auditMailCo, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=mail");
        await ConfirmChatAsync(database, OtherChat, auditContactCo, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=contact_details");
        await ConfirmChatAsync(database, OtherChat, auditMsgCo, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=messages");
        await ConfirmChatAsync(database, OtherChat, auditNameCo, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=name_only");
        await ConfirmChatAsync(database, privateChatJid, privateContact, WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Phone, "phone=447700900398");

        var reads = new EfWhatsAppReads(Factory(database));
        var all = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 0, 50), CancellationToken.None);

        Assert.Equal(8, all.Total);
        Assert.Equal(
            [
                "Phone Claim Source",
                "Shared Repairer",
                "Conflict Repairer",
                "Verified Direct Repairer",
                "Audit Contact Co",
                "Audit Mail Co",
                "Audit Msg Co",
                "Audit Name Co"
            ],
            all.Links.Select(row => row.ContactName).ToArray());
        Assert.False(all.Links[0].RoleAlreadyConfirmed);
        Assert.True(all.Links[1].ChatIsGroup);
        Assert.True(all.Links[2].RoleAlreadyConfirmed);
        Assert.Equal(all.Links[0].ChatId, all.Links[2].ChatId);

        // Paging across the audit contact_details / mail rank tie keeps every row once.
        var tieFirst = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 4, 1), CancellationToken.None);
        var tieSecond = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 5, 1), CancellationToken.None);
        Assert.Equal(8, tieFirst.Total);
        Assert.Equal(8, tieSecond.Total);
        Assert.Equal("Audit Contact Co", Assert.Single(tieFirst.Links).ContactName);
        Assert.Equal("Audit Mail Co", Assert.Single(tieSecond.Links).ContactName);

        // Category=All includes Private chats; Contact and Search narrow as on the chat list.
        var withPrivate = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 0, 50, WhatsAppContactFilter.Any, WhatsAppAuditCategories.All),
            CancellationToken.None);
        Assert.Equal(9, withPrivate.Total);
        Assert.Equal("Private Contact", withPrivate.Links[1].ContactName);

        var confirmedRepairerChats = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 0, 50, WhatsAppContactFilter.Repairer),
            CancellationToken.None);
        Assert.Equal(2, confirmedRepairerChats.Total);
        Assert.All(confirmedRepairerChats.Links, row => Assert.Equal("A garage", row.ChatName));

        var searched = await reads.ListSuggestedLinksAsync(
            new(WhatsAppChatScope.SuggestedLinks, "Oakwood", 0, 50), CancellationToken.None);
        Assert.Equal(1, searched.Total);
        Assert.Equal("Shared Repairer", Assert.Single(searched.Links).ContactName);

        // Existing chat-level SuggestedLinks scope (used by MCP) keeps one row per chat.
        var mcpChats = await reads.ListChatsAsync(
            new(WhatsAppChatScope.SuggestedLinks, null, 0, 50), CancellationToken.None);
        Assert.Equal(3, mcpChats.Total);
        Assert.Equal(3, mcpChats.Chats.Count);
    }

    [Fact]
    public async Task AContactsFeedCanBeNarrowedBySinceTextAndTheCaseItIsNotOn()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 54);
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("old", ContactChat, At, "old news"),
            Message("plate", ContactChat, At.AddHours(1), "ours is AB12 CDE") with { FreshRegistrations = ["AB12 CDE"] },
            Message("filed", ContactChat, At.AddHours(2), "already filed"),
            Message("compact", ContactChat, At.AddHours(3), "pic") with { FreshRegistrations = ["XY34ZZZ"] });
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        await LinkAsync(database, caseId, "filed", automatic: false);
        var reads = new EfWhatsAppReads(Factory(database));
        var page = new WhatsAppPage(null, null, 10);

        var since = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(At.AddMinutes(30), null, null), page, CancellationToken.None);
        var text = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "AB12", null), page, CancellationToken.None);
        var notOn = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, null, caseId), page, CancellationToken.None);

        Assert.Equal(3, since.Count);
        Assert.Equal("plate", since[2].ProviderMessageId);
        Assert.Equal("plate", Assert.Single(text).ProviderMessageId);
        Assert.Equal(3, notOn.Count);
        Assert.DoesNotContain(notOn, row => row.ProviderMessageId == "filed");

        var spacedForCompact = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "XY34 ZZZ", null), page, CancellationToken.None);
        var compactForSpaced = await reads.ListFromContactAsync(
            contact, new WhatsAppContactFeedFilter(null, "ab12cde", null), page, CancellationToken.None);
        Assert.Equal("compact", Assert.Single(spacedForCompact).ProviderMessageId);
        Assert.Equal("plate", Assert.Single(compactForSpaced).ProviderMessageId);
    }

    [Fact]
    public async Task MessagesAtTheSameTimeAreOrderedAndPagedByTheDatabasesOrderOfTheirIds()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("seed", ContactChat, At.AddDays(-1), "seed"));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        // SQL Server orders a uniqueidentifier by its last six bytes first, .NET by its first four: these disagree.
        var first = new Guid("00000001-0000-0000-0000-000000000003");
        var second = new Guid("00000002-0000-0000-0000-000000000002");
        var third = new Guid("00000003-0000-0000-0000-000000000001");
        await using (var context = await database.CreateContextAsync())
        {
            foreach (var (id, key) in new[] { (first, "burst-1"), (second, "burst-2"), (third, "burst-3") })
            {
                context.Add(new RetainedWhatsAppMessageEntity
                {
                    Id = id,
                    ChatId = chatId,
                    ProviderMessageId = key,
                    TimestampUtc = At,
                    MessageType = "image",
                    TriageDisposition = "Undecided",
                    RetainedAtUtc = At,
                    UpdatedAtUtc = At,
                    Version = 1
                });
            }

            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var newest = await reads.ListThreadAsync(chatId, new(null, null, 2), CancellationToken.None);
        var last = newest[^1].Message;
        var rest = await reads.ListThreadAsync(chatId, new(last.TimestampUtc, last.MessageId, 2), CancellationToken.None);

        Assert.Equal(2, newest.Count);
        Assert.Equal(2, rest.Count);
        var order = newest.Concat(rest).Select(item => item.Message.ProviderMessageId).ToList();
        Assert.Equal("burst-1", order[0]);
        Assert.Equal("burst-2", order[1]);
        Assert.Equal("burst-3", order[2]);
        Assert.Equal("seed", order[3]);
    }

    [Fact]
    public async Task ARowCarriesTheLinksIdsTheLinksThatEndedAndItsChatsFileSetting()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 55);
        var otherCaseId = await SeedCaseAsync(database, 56);
        await ApplyAsync(database, Message("m1", ContactChat, At, "hello"));
        await LinkAsync(database, caseId, "m1", automatic: false, promotedDocument: Guid.NewGuid());
        await LinkAsync(database, otherCaseId, "m1", automatic: false, ended: true);
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlAsync($"UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
        }

        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");

        var row = Assert.Single(await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None));
        Assert.False(row.LinkAsksForFile);
        Assert.False(row.ChatHasConfirmedContact);
        Assert.False(row.ChatCollectsFiles);
        Assert.NotNull(Assert.Single(row.Cases).PromotedCaseDocumentId);
        var ended = Assert.Single(row.EndedLinks);
        Assert.Equal("QDOS31056", ended.CaseReference);
        Assert.Equal("wrong Case", ended.UnlinkReason);
        var header = await reads.ReadChatAsync(chatId, CancellationToken.None);
        Assert.False(header!.AutoIngestImagesOverride);
        Assert.True(header.Version > 0);

        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        Assert.True(Assert.Single(await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None)).ChatHasConfirmedContact);
    }

    [Fact]
    public async Task AMessageThatStandsLinkedToACaseAsksForItsFileUntilItIsUnlinkedOrTheFileIsHeld()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 61);
        await ApplyAsync(
            database,
            FileMessage("linked", At.AddMinutes(-9), "image/png"),
            FileMessage("video", At.AddMinutes(-8), "video/mp4"),
            FileMessage("large", At.AddMinutes(-7), "application/pdf") with { FileSize = StageWhatsAppMedia.MaximumBytes + 1 },
            FileMessage("uncached", At.AddMinutes(-6), "image/jpeg") with { IsMediaLocallyCached = false },
            FileMessage("ended", At.AddMinutes(-5), "image/jpeg"),
            FileMessage("revoked", At.AddMinutes(-4), "image/jpeg") with { RevokedAtUtc = At },
            FileMessage("unlinked", At.AddMinutes(-3), "image/jpeg"));
        foreach (var id in new[] { "linked", "video", "large", "uncached", "revoked" })
        {
            await LinkAsync(database, caseId, id, automatic: id == "linked");
        }

        await LinkAsync(database, caseId, "ended", automatic: false, ended: true);
        var store = new EfWhatsAppStore(Factory(database));
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Requested() =>
            [.. (await store.GetInstructionsAsync("reader", CancellationToken.None)).RequestedMedia.Select(item => item.ProviderMessageId)];
        async Task<bool> Accepts(string id) =>
            (await store.FindMediaTargetAsync(id, CancellationToken.None))!.LinkedToCase;

        Assert.Equal("linked", Assert.Single(await Requested()));
        Assert.True(await Accepts("linked"));
        Assert.False(await Accepts("ended"));
        Assert.False(await Accepts("revoked"));
        Assert.False(await Accepts("unlinked"));
        var rows = await reads.ListForCaseAsync(caseId, new(null, null, 10), CancellationToken.None);
        Assert.Equal("linked", Assert.Single(rows, row => row.LinkAsksForFile).ProviderMessageId);

        // A file cached after the link is asked for then; one that is held, or whose link ends, no longer is.
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsMediaLocallyCachedOnHost = 1 WHERE ProviderMessageId = N'uncached'");
        Assert.Equal(["linked", "uncached"], await Requested());
        await store.RecordStagedMediaAsync("default",
            "linked", WhatsAppMediaKeys.KeyOf(new string('D', 64)), new string('D', 64), 1, At, CancellationToken.None);
        Assert.Equal("uncached", Assert.Single(await Requested()));
        await database.ExecuteAsync("UPDATE WhatsAppMessageCaseLinks SET UnlinkedAtUtc = LinkedAtUtc WHERE OperationKey = N'key-uncached'");
        Assert.Empty(await Requested());
    }

    [Fact]
    public async Task ARowSaysWhatItCarriesAndARevokedMessageCarriesNeitherAPictureNorAPlace()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var picture = Message("picture", ContactChat, At, null) with
        {
            MessageType = "image",
            MimeType = "image/jpeg",
            InlineThumbnailBase64 = Convert.ToBase64String(jpeg),
            LocationText = "Unit 4, Example Road",
            Latitude = 51.5,
            Longitude = -0.12,
            PollName = "Which day?",
            EventName = "Site visit"
        };
        await ApplyAsync(
            database,
            picture,
            picture with { ProviderMessageId = "revoked", TimestampUtc = At.AddMinutes(1), RevokedAtUtc = At.AddMinutes(2) },
            FileMessage("video", At.AddMinutes(2), "video/mp4") with { MessageType = "video" });
        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");

        var rows = (await reads.ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None))
            .ToDictionary(item => item.Message.ProviderMessageId, item => item.Message, StringComparer.Ordinal);
        var held = rows["picture"];
        Assert.True(held.HasThumbnail);
        Assert.Equal("Unit 4, Example Road", held.LocationText);
        Assert.Equal(51.5, held.Latitude);
        Assert.Equal(-0.12, held.Longitude);
        Assert.Equal("Which day?", held.PollName);
        Assert.Equal("Site visit", held.EventName);
        var revoked = rows["revoked"];
        Assert.False(revoked.HasThumbnail);
        Assert.Null(revoked.LocationText);
        Assert.Null(revoked.Latitude);
        Assert.Null(revoked.Longitude);
        Assert.Null(revoked.PollName);
        Assert.Null(revoked.EventName);
        Assert.False(rows["video"].HasThumbnail);

        Assert.Equal(jpeg, await reads.FindThumbnailAsync(held.MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(revoked.MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(rows["video"].MessageId, CancellationToken.None));
        Assert.Null(await reads.FindThumbnailAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ARowSaysItsDecisionAndTheVersionAMarkMoves()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 58);
        await ApplyAsync(database, Message("t1", ContactChat, At, "t1"), Message("t2", ContactChat, At.AddMinutes(1), "t2"));
        await LinkAsync(database, caseId, "t2", automatic: true);
        var reads = new EfWhatsAppReads(Factory(database));
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");

        async Task<Dictionary<string, WhatsAppMessageRow>> RowsAsync() =>
            (await reads.ListThreadAsync(chatId, new(null, null, 10), CancellationToken.None))
                .ToDictionary(item => item.Message.ProviderMessageId, item => item.Message, StringComparer.Ordinal);

        var rows = await RowsAsync();
        Assert.Equal("Undecided", rows["t1"].Decision);
        Assert.Equal("Undecided", rows["t2"].Decision);
        Assert.Equal(1, rows["t1"].Version);
        Assert.Equal(1, rows["t2"].Version);

        // A mark moves the version; a link, made before, did not.
        await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(ActionActor.Automation("grant-1"), [rows["t1"].MessageId], WhatsAppTriageDecision.NoCaseNeeded, null, "mcp:mark-1"),
            At.AddMinutes(5),
            CancellationToken.None);
        rows = await RowsAsync();
        Assert.Equal("NoCaseNeeded", rows["t1"].Decision);
        Assert.Equal(2, rows["t1"].Version);
        Assert.Equal("Undecided", rows["t2"].Decision);
        Assert.Equal(1, rows["t2"].Version);
    }

    [Fact]
    public async Task TheUndecidedListingIsWhatTheRuleLeftOnceItIsFinishedWithIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 59);
        await ApplyAsync(
            database,
            Message("u1", ContactChat, At, "u1"),
            Message("u2", ContactChat, At.AddMinutes(1), "u2"),
            Message("m1", ContactChat, At.AddMinutes(2), "marked"),
            Message("l1", ContactChat, At.AddMinutes(3), "linked"),
            Message("e1", ContactChat, At.AddMinutes(4), "ended"),
            Message("r1", ContactChat, At.AddMinutes(5), "revoked") with { RevokedAtUtc = At.AddMinutes(6) },
            Message("o1", OtherChat, At.AddMinutes(7), "other chat"),
            Message("n-album", ContactChat, At.AddMinutes(8), null) with { MessageType = "album" },
            Message("n-call", ContactChat, At.AddMinutes(9), null) with { MessageType = "call_log" },
            Message("shot-unmarked", ContactChat, At.AddMinutes(10), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-skipped", ContactChat, At.AddMinutes(11), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-member", ContactChat, At.AddMinutes(12), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-awaiting", ContactChat, At.AddMinutes(13), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-merged", ContactChat, At.AddMinutes(14), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-open", ContactChat, At.AddMinutes(15), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-resolved", ContactChat, At.AddMinutes(16), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-filed", ContactChat, At.AddMinutes(17), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-processing", ContactChat, At.AddMinutes(18), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-failed", ContactChat, At.AddMinutes(19), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-origin", ContactChat, At.AddMinutes(20), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-sibling", ContactChat, At.AddMinutes(21), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-complete", ContactChat, At.AddMinutes(24), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-pending", ContactChat, At.AddMinutes(25), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("shot-alone", ContactChat, At.AddMinutes(26), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("p1", GroupChat, At.AddMinutes(22), "private"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{GroupChat}'");
        await LinkAsync(database, caseId, "l1", automatic: true);
        await LinkAsync(database, caseId, "e1", automatic: false, ended: true);
        var mark = new EfWhatsAppTriageStore(Factory(database));
        var actor = ActionActor.Automation("grant-1");
        await mark.MarkAsync(
            new(actor, [await MessageIdAsync(database, "m1")], WhatsAppTriageDecision.NoCaseNeeded, null, "mcp:mark-1"),
            At.AddMinutes(30),
            CancellationToken.None);
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.SkippedKey}' WHERE ProviderMessageId = N'shot-skipped'");
        foreach (var name in new[] { "shot-member", "shot-awaiting", "shot-merged", "shot-open", "shot-resolved", "shot-filed", "shot-processing", "shot-failed", "shot-origin", "shot-sibling", "shot-complete", "shot-pending", "shot-alone" })
        {
            await database.ExecuteAsync(
                $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'wa-member' WHERE ProviderMessageId = N'{name}'");
        }

        // A fresh message retained ninety minutes in: inside the hour and three minutes the rule may still be settling a burst.
        await ApplyRetainedAsync(database, At.AddMinutes(90), Message("toofresh", OtherChat, At.AddMinutes(23), "fresh"));

        var reads = new EfWhatsAppReads(Factory(database));
        var now = At.AddHours(2);
        async Task<string[]> ListedAsync(DateTimeOffset nowUtc) =>
            [.. (await reads.ListUndecidedAsync(new(null, null, 20), nowUtc - ReadWhatsAppChats.YieldToAssociationFor, CancellationToken.None))
                .Select(row => row.ProviderMessageId)];

        // Decided, revoked, linked and ended-linked messages are out; so are the non-content types and every
        // photograph the rule is not finished with; the skipped one is in, and the rest page newest first.
        Assert.Equal(["shot-skipped", "o1", "u2", "u1"], await ListedAsync(now));
        var first = await reads.ListUndecidedAsync(new(null, null, 2), now - ReadWhatsAppChats.YieldToAssociationFor, CancellationToken.None);
        Assert.Equal(["shot-skipped", "o1"], first.Select(row => row.ProviderMessageId).ToArray());
        Assert.Equal("Undecided", first[0].Decision);
        Assert.Equal(1, first[0].Version);
        var second = await reads.ListUndecidedAsync(
            new(first[^1].TimestampUtc, first[^1].MessageId, 2), now - ReadWhatsAppChats.YieldToAssociationFor, CancellationToken.None);
        Assert.Equal(["u2", "u1"], second.Select(row => row.ProviderMessageId).ToArray());

        // Once its receipt exists, a photograph is the rule's while its intake is in motion, and is offered once nothing
        // more can come of it: the record merged or was closed, the Unidentified item was resolved, the work item completed
        // or failed for good, with or without a record. A work item still retrying holds it whatever its age.
        var awaiting = await AddReceiptAsync(database, "awaiting");
        var merged = await AddReceiptAsync(database, "merged");
        var open = await AddReceiptAsync(database, "open");
        var resolved = await AddReceiptAsync(database, "resolved");
        var filed = await AddReceiptAsync(database, "filed");
        var processing = await AddReceiptAsync(database, "processing");
        var failedForGood = await AddReceiptAsync(database, "failed");
        await AddIntakeRecordAsync(database, awaiting, "awaiting_instruction");
        await AddIntakeRecordAsync(database, merged, "merged_into_instruction_case", caseId);
        await AddUnidentifiedAsync(database, open, "Open");
        await AddUnidentifiedAsync(database, resolved, "Resolved");
        foreach (var receipt in new[] { awaiting, merged, open, resolved, filed, failedForGood })
        {
            await AddIntakeChainAsync(database, receipt, "completed");
        }

        await AddIntakeChainAsync(database, processing, "retry_scheduled");

        // A burst whose record one member originates for the whole group: its other member is held too, until the record merges.
        var origin = await AddReceiptAsync(database, "origin");
        var sibling = await AddReceiptAsync(database, "sibling");
        var group = await AddIntakeChainAsync(database, origin, "completed", group: Guid.NewGuid());
        await AddIntakeChainAsync(database, sibling, "completed", group: group!.Value);
        await AddIntakeRecordAsync(database, origin, "awaiting_instruction", null, group);

        // Before any outcome: one member's finished work does not pass a sibling's still-pending intake, and a group
        // with a declared member not yet arrived is still receiving.
        var complete = await AddReceiptAsync(database, "complete");
        var pending = await AddReceiptAsync(database, "pending");
        var preOutcome = await AddIntakeChainAsync(database, complete, "completed", group: Guid.NewGuid());
        await AddIntakeChainAsync(database, pending, "pending", group: preOutcome!.Value);
        var alone = await AddReceiptAsync(database, "alone");
        var receiving = await AddIntakeChainAsync(database, alone, "completed", group: Guid.NewGuid());

        foreach (var (name, receipt) in new[]
                 {
                     ("shot-awaiting", awaiting), ("shot-merged", merged), ("shot-open", open), ("shot-resolved", resolved),
                     ("shot-filed", filed), ("shot-processing", processing), ("shot-failed", failedForGood),
                     ("shot-origin", origin), ("shot-sibling", sibling), ("shot-complete", complete), ("shot-pending", pending),
                     ("shot-alone", alone)
                 })
        {
            await database.ExecuteAsync(
                $"UPDATE RetainedWhatsAppMessages SET IntakeReceiptId = '{receipt:D}' WHERE ProviderMessageId = N'{name}'");
        }

        Assert.Equal(
            ["shot-failed", "shot-filed", "shot-resolved", "shot-merged", "shot-skipped", "o1", "u2", "u1"],
            await ListedAsync(now));

        await database.ExecuteAsync(
            "UPDATE ImageIntakes SET LifecycleState = 'merged_into_instruction_case', LifecycleVersion = 2, "
            + $"MergedIntoCaseId = '{caseId:D}', MergedIntoCaseReference = 'QDOS310059' WHERE OriginReceiptId = '{origin:D}'");
        Assert.Equal(
            ["shot-sibling", "shot-origin", "shot-failed", "shot-filed", "shot-resolved", "shot-merged", "shot-skipped", "o1", "u2", "u1"],
            await ListedAsync(now));

        // Once the sibling's work item completes, both members are offered; the group still one member short is not.
        await database.ExecuteAsync($"UPDATE IntakeWorkItems SET State = 'completed' WHERE ProcessedReceiptId = '{pending:D}'");
        Assert.Equal(
            ["shot-pending", "shot-complete", "shot-sibling", "shot-origin", "shot-failed", "shot-filed", "shot-resolved", "shot-merged", "shot-skipped", "o1", "u2", "u1"],
            await ListedAsync(now));
        await AddIntakeChainAsync(database, await AddReceiptAsync(database, "arrived"), "completed", group: receiving!.Value);
        Assert.Equal(
            ["shot-alone", "shot-pending", "shot-complete", "shot-sibling", "shot-origin", "shot-failed", "shot-filed", "shot-resolved", "shot-merged", "shot-skipped", "o1", "u2", "u1"],
            await ListedAsync(now));

        // Past the hour and three minutes, the fresh message leads; a mark takes a message out.
        await mark.MarkAsync(
            new(actor, [await MessageIdAsync(database, "o1")], WhatsAppTriageDecision.NoCaseNeeded, null, "mcp:mark-2"),
            At.AddHours(2),
            CancellationToken.None);
        Assert.Equal(
            ["shot-alone", "shot-pending", "shot-complete", "toofresh", "shot-sibling", "shot-origin", "shot-failed", "shot-filed", "shot-resolved", "shot-merged", "shot-skipped", "u2", "u1"],
            await ListedAsync(now.AddHours(1)));
    }

    private static async Task<Guid> AddReceiptAsync(LocalDbTestDatabase database, string token)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.IntakeReceipts.Add(new IntakeReceiptEntity
        {
            Id = id,
            SourceFileName = "shot.jpg",
            MediaType = "image/jpeg",
            SourceLength = 3,
            SourceHash = $"{id:N}{id:N}",
            SourceChannel = "whatsapp",
            ExternalReceiptToken = "wa-" + token,
            ReceivedAtUtc = At,
            ProcessedAtUtc = At,
            SourceReaderKey = "test",
            SourceReaderVersion = "1",
            Version = 1,
            Decision = "needs_sorting",
            DecisionReason = "test",
            EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
            FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
            OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task AddIntakeRecordAsync(
        LocalDbTestDatabase database, Guid receiptId, string lifecycleState, Guid? mergedInto = null, Guid? group = null)
    {
        await using var context = await database.CreateContextAsync();
        context.ImageIntakes.Add(new ImageIntakeEntity
        {
            Id = Guid.NewGuid(),
            OriginReceiptId = receiptId,
            SubmissionGroupId = group,
            SourceChannel = "whatsapp",
            ExternalReceiptToken = $"wa-{receiptId:N}",
            SourceHash = new string('s', 64),
            EvaluationRevisionId = Guid.NewGuid(),
            NormalizedVehicleRegistration = "ST34UVW",
            ImageIntakeReference = "ST34UVW-" + receiptId.ToString("N")[..6].ToUpperInvariant(),
            CreatedAtUtc = At,
            CreatedByActorKind = "SystemWorker",
            CreatedByActorSubjectId = "image-intake-automation",
            Reason = "Registered.",
            CreationOperationKey = $"image-intake-register:group:{receiptId:N}",
            RequestFingerprint = new string('a', 64),
            LifecycleState = lifecycleState,
            LifecycleVersion = lifecycleState == "awaiting_instruction" ? 1 : 2,
            MergedIntoCaseId = mergedInto
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// The intake behind a processed receipt, as the pipeline leaves it: a staged
    /// receipt, its evaluation into the processed one, its work item in the given
    /// state, and, for a burst, its membership of the group.
    /// </summary>
    private static async Task<Guid?> AddIntakeChainAsync(
        LocalDbTestDatabase database, Guid receiptId, string workState, Guid? group = null, int expectedMembers = 2)
    {
        await using var context = await database.CreateContextAsync();
        var staged = Guid.NewGuid();
        context.AddRange(
            new IntakeStagedReceiptEntity
            {
                Id = staged, SourceFileName = "shot.jpg", MediaType = "image/jpeg",
                SourceLength = 3, SourceHash = new string('a', 64), SourceChannel = "whatsapp",
                ExternalReceiptToken = "wa-chain-" + receiptId.ToString("N"), ReceivedAtUtc = At,
                Actor = "whatsapp-burst", StorageKey = "wa/" + receiptId.ToString("N"), StagedAtUtc = At
            },
            new IntakeEvaluationEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = staged, ProcessedReceiptId = receiptId, Revision = 1, EvaluatedAtUtc = At
            },
            new IntakeWorkItemEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = staged, OperationKey = "wa-chain:" + receiptId.ToString("N"),
                State = workState, AttemptCount = 1, DueAtUtc = At, ProcessedReceiptId = receiptId
            });
        if (group is { } groupId)
        {
            context.IntakeSubmissionGroupMembers.Add(new IntakeSubmissionGroupMemberEntity
            {
                Id = Guid.NewGuid(), GroupId = groupId,
                Ordinal = await context.IntakeSubmissionGroupMembers.CountAsync(item => item.GroupId == groupId),
                StagedReceiptId = staged,
                SourceFileName = "shot.jpg", SourceHash = new string('a', 64), AddedAtUtc = At
            });
            if (!await context.IntakeSubmissionGroups.AnyAsync(item => item.Id == groupId))
            {
                context.IntakeSubmissionGroups.Add(new IntakeSubmissionGroupEntity
                {
                    Id = groupId, SourceChannel = "whatsapp", SubmissionToken = "wa-chain-" + groupId.ToString("N"),
                    ExpectedMemberCount = expectedMembers, Actor = "whatsapp-burst", ReceivedAtUtc = At, Version = 1
                });
            }
        }

        await context.SaveChangesAsync();
        return group;
    }

    private static async Task AddUnidentifiedAsync(LocalDbTestDatabase database, Guid receiptId, string state)
    {
        await using var context = await database.CreateContextAsync();
        var sequence = Interlocked.Increment(ref UnidentifiedSequence);
        context.UnidentifiedItems.Add(new UnidentifiedItemEntity
        {
            Id = Guid.NewGuid(),
            Sequence = sequence,
            Reference = UnidentifiedReferenceFormat.Create(sequence),
            OriginKind = UnidentifiedOriginKind.Receipt.ToString(),
            OriginId = receiptId,
            ReasonCode = "NoRegistration",
            SafeDetail = "No plate read.",
            RegistrationOperationKey = $"unidentified-register:{receiptId:N}",
            RegistrationFingerprint = new string('f', 64),
            State = state,
            CreatedAtUtc = At,
            CreatedByActorKind = "SystemWorker",
            CreatedByActorSubjectId = "image-intake-automation",
            CreatedByActorRolesJson = "[]"
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task AMessageWindowCarriesThePlateReadsOfItsPhotographsAndNoOtherReadDoes()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("shot", ContactChat, At, null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("revoked-shot", ContactChat, At.AddMinutes(1), null) with
            {
                MessageType = "image", MimeType = "image/jpeg", RevokedAtUtc = At.AddMinutes(2)
            },
            Message("after", ContactChat, At.AddMinutes(3), "AB12 CDE please"));
        var receiptId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var revokedReceiptId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "shot.jpg",
                MediaType = "image/jpeg",
                SourceLength = 1,
                SourceHash = new string('1', 64),
                SourceChannel = "whatsapp",
                ExternalReceiptToken = "plate-window",
                ReceivedAtUtc = At,
                ProcessedAtUtc = At,
                SourceReaderKey = "whatsapp-window-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "needs_sorting",
                DecisionReason = "Test fixture",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            context.Add(new IntakeReceiptEntity
            {
                Id = revokedReceiptId,
                SourceFileName = "shot.jpg",
                MediaType = "image/jpeg",
                SourceLength = 1,
                SourceHash = new string('2', 64),
                SourceChannel = "whatsapp",
                ExternalReceiptToken = "plate-window-revoked",
                ReceivedAtUtc = At,
                ProcessedAtUtc = At,
                SourceReaderKey = "whatsapp-window-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "needs_sorting",
                DecisionReason = "Test fixture",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            });
            context.Add(new IntakeAssetEntity
            {
                Id = assetId,
                IntakeReceiptId = receiptId,
                SourceLabel = "shot.jpg",
                FileName = "shot.jpg",
                MediaType = "image/jpeg",
                Kind = "attachment",
                Disposition = "attachment",
                ContentLength = 1,
                ContentHash = new string('a', 64),
                StorageKey = $"test/{assetId:N}"
            });
            context.AddRange(
                new ImageVrmSuggestionEntity
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = receiptId, IntakeAssetId = assetId,
                    StorageKey = $"test/{assetId:N}", ContentHash = new string('b', 64),
                    EngineKey = "onnx", EngineVersion = "1", ModelHashes = "m",
                    Outcome = "suggested", SuggestedRegistration = "AB12CDE", Confidence = 0.91,
                    OccurredAtUtc = At, OperationKey = "plate-window-1", Disposition = "pending"
                },
                new ImageVrmSuggestionEntity
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = receiptId, IntakeAssetId = assetId,
                    StorageKey = $"test/{assetId:N}", ContentHash = new string('c', 64),
                    EngineKey = "onnx", EngineVersion = "1", ModelHashes = "m",
                    Outcome = "suggested", SuggestedRegistration = "CD99EFG", Confidence = 0.4,
                    OccurredAtUtc = At.AddSeconds(1), OperationKey = "plate-window-2", Disposition = "dismissed"
                },
                new ImageVrmSuggestionEntity
                {
                    Id = Guid.NewGuid(), IntakeReceiptId = revokedReceiptId, IntakeAssetId = assetId,
                    StorageKey = $"/test/{assetId:N}", ContentHash = new string('d', 64),
                    EngineKey = "onnx", EngineVersion = "1", ModelHashes = "m",
                    Outcome = "suggested", SuggestedRegistration = "ZZ99ZZZ", Confidence = 0.99,
                    OccurredAtUtc = At.AddSeconds(2), OperationKey = "plate-window-3", Disposition = "pending"
                });
            await context.SaveChangesAsync();
        }

        var shot = await MessageIdAsync(database, "shot");
        var after = await MessageIdAsync(database, "after");
        var revoked = await MessageIdAsync(database, "revoked-shot");
        await database.ExecuteAsync($"UPDATE RetainedWhatsAppMessages SET IntakeReceiptId = '{receiptId:D}' WHERE Id = '{shot:D}'");
        // A revoked photograph keeps its receipt; what it read is gone with it.
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET IntakeReceiptId = '{revokedReceiptId:D}' WHERE Id = '{revoked:D}'");
        var reads = new EfWhatsAppReads(Factory(database));

        var window = await reads.ReadWindowAsync(shot, 1, 1, CancellationToken.None);
        Assert.NotNull(window);
        var readings = Assert.Single(window.PlateReads);
        Assert.Equal(shot, readings.Key);
        Assert.Collection(
            readings.Value,
            item =>
            {
                Assert.Equal("AB12CDE", item.Registration);
                Assert.Equal(0.91, item.Confidence);
                Assert.Equal("suggested", item.Outcome);
                Assert.Equal("pending", item.Disposition);
            },
            item =>
            {
                Assert.Equal("CD99EFG", item.Registration);
                Assert.Equal("dismissed", item.Disposition);
            });

        // A window around a message with no photograph has none; one beside a revoked photograph
        // carries the live photograph's reads and nothing under the revoked one's key.
        Assert.Empty((await reads.ReadWindowAsync(after, 1, 0, CancellationToken.None))!.PlateReads);
        var besideRevoked = (await reads.ReadWindowAsync(after, 2, 0, CancellationToken.None))!;
        Assert.Equal(3, besideRevoked.Messages.Count);
        Assert.False(besideRevoked.PlateReads.ContainsKey(revoked));
        var live = Assert.Single(besideRevoked.PlateReads);
        Assert.Equal(shot, live.Key);
        Assert.Collection(
            live.Value,
            item => Assert.Equal("AB12CDE", item.Registration),
            item => Assert.Equal("CD99EFG", item.Registration));
    }

    private static long UnidentifiedSequence;

    private static WhatsAppMessageInput FileMessage(string id, DateTimeOffset at, string mimeType) =>
        Message(id, ContactChat, at, null) with
        {
            MessageType = "document",
            FileName = id,
            MimeType = mimeType,
            FileSize = 1024,
            FileHash = "hash-" + id,
            IsMediaLocallyCached = true
        };

    [Fact]
    public async Task ACollectionSettingMovesTheChatFromItsVersion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("m1", ContactChat, At, null));
        var commands = new EfWhatsAppChatCommands(Factory(database));
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var version = await database.ScalarAsync<long>($"SELECT Version FROM WhatsAppChats WHERE Id = '{chatId:D}'");
        var off = await commands.SetAsync(new(administrator, chatId, false, version, "collect-1"), At, CancellationToken.None);
        Assert.False(off.Collect);
        Assert.Equal(version + 1, off.Version);
        var replay = await commands.SetAsync(new(administrator, chatId, false, version, "collect-1"), At, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(off.Version, replay.Version);
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => commands.SetAsync(new(administrator, chatId, true, version, "collect-1"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.StaleVersion,
            await ErrorAsync(() => commands.SetAsync(new(administrator, chatId, true, version, "collect-2"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ChatNotFound,
            await ErrorAsync(() => commands.SetAsync(new(administrator, Guid.NewGuid(), true, 1, "collect-3"), At, CancellationToken.None)));
        var cleared = await commands.SetAsync(new(administrator, chatId, null, off.Version, "collect-4"), At, CancellationToken.None);
        Assert.Null(cleared.Collect);
        var clearedReplay = await commands.SetAsync(new(administrator, chatId, null, off.Version, "collect-4"), At, CancellationToken.None);
        Assert.True(clearedReplay.Replayed);
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM WhatsAppChats WHERE Id = '{chatId:D}' AND AutoIngestImagesOverride IS NULL"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chat_file_collection_set'"));
    }

    [Fact]
    public async Task ACategoryMovesTheChatFromItsVersionAndLeavesOneHistoryLinePerChange()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("m1", ContactChat, At, null));
        var commands = new EfWhatsAppChatCommands(Factory(database));
        IWhatsAppChatCategory categories = commands;
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var version = await database.ScalarAsync<long>($"SELECT Version FROM WhatsAppChats WHERE Id = '{chatId:D}'");
        Assert.Equal(1, await database.ScalarAsync<int>($"SELECT COUNT(*) FROM WhatsAppChats WHERE Id = '{chatId:D}' AND AuditSeedCategory IS NULL"));

        var made = await categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Private", version, "category-1"), At, CancellationToken.None);
        Assert.Equal("Private", made.Category);
        Assert.Equal(version + 1, made.Version);
        Assert.False(made.Replayed);
        var replay = await categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Private", version, "category-1"), At, CancellationToken.None);
        Assert.True(replay.Replayed);
        Assert.Equal(made.Version, replay.Version);
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Business", version, "category-1"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.StaleVersion,
            await ErrorAsync(() => categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Business", version, "category-2"), At, CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.ChatNotFound,
            await ErrorAsync(() => categories.SetAsync(new WhatsAppChatCategoryChange(staff, Guid.NewGuid(), "Business", 1, "category-3"), At, CancellationToken.None)));

        // The category the chat already has: no new version and no history line.
        var same = await categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Private", made.Version, "category-4"), At, CancellationToken.None);
        Assert.False(same.Replayed);
        Assert.Equal(made.Version, same.Version);

        var back = await categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Business", made.Version, "category-5"), At, CancellationToken.None);
        Assert.Equal("Business", back.Category);
        Assert.Equal(made.Version + 1, back.Version);
        Assert.Equal("Business", await database.ScalarAsync<string>($"SELECT AuditSeedCategory FROM WhatsAppChats WHERE Id = '{chatId:D}'"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chat_category_set'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_chat_category_set' AND CorrelationId = N'category-5' AND BeforeJson LIKE N'%Private%' AND AfterJson LIKE N'%Business%'"));

        // The file-collection setting keeps its own key space on the same chat.
        var collect = await commands.SetAsync(new WhatsAppChatFileIntakeChange(ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]), chatId, false, back.Version, "category-5b"), At, CancellationToken.None);
        Assert.Equal(back.Version + 1, collect.Version);
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => categories.SetAsync(new WhatsAppChatCategoryChange(staff, chatId, "Private", collect.Version, "category-5b"), At, CancellationToken.None)));
    }

    [Fact]
    public async Task TwoHistoryRowsUnderOneOperationKeyAnswerOperationConflict()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("m1", ContactChat, At, null),
            Message("m2", OtherChat, At.AddMinutes(1), null));
        var factory = Factory(database);
        var commands = new EfWhatsAppChatCommands(factory);
        IWhatsAppChatCategory categories = commands;
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        var firstChatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ContactChat}'");
        var secondChatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");
        var version = await database.ScalarAsync<long>($"SELECT Version FROM WhatsAppChats WHERE Id = '{firstChatId:D}'");

        await using (var context = await factory.CreateDbContextAsync())
        {
            Guid[] chatIds = [firstChatId, secondChatId];
            foreach (var seededChatId in chatIds)
            {
                context.ActionHistory.Add(new ActionHistoryEntity
                {
                    Id = Guid.NewGuid(),
                    AggregateType = "whatsapp_chat",
                    AggregateId = seededChatId.ToString("D"),
                    EventKind = "whatsapp_chat_category_set",
                    ActorKind = nameof(ActorKind.Staff),
                    ActorSubjectId = staff.SubjectId,
                    ActorRolesJson = "[\"User\"]",
                    OccurredAtUtc = At,
                    Outcome = "Succeeded",
                    CorrelationId = "duplicate-chat-key",
                    AfterJson = "{\"Category\":\"Private\"}",
                    PolicyVersion = "whatsapp-chat-commands/v1"
                });
            }

            await context.SaveChangesAsync();
        }

        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => categories.SetAsync(
                new WhatsAppChatCategoryChange(staff, firstChatId, "Private", version, "duplicate-chat-key"),
                At,
                CancellationToken.None)));
        Assert.Equal(
            WhatsAppLinkError.OperationConflict,
            await ErrorAsync(() => commands.SetAsync(
                new WhatsAppChatFileIntakeChange(administrator, firstChatId, false, version, "duplicate-chat-key"),
                At,
                CancellationToken.None)));
    }

    [Fact]
    public async Task AFilingIsKeptOnTheStandingLinkOnceAndAnEndedOrMissingLinkRefusesIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 57);
        await ApplyAsync(
            database,
            Message("shot", ContactChat, At, null) with { FileHash = new string('A', 64), IsMediaLocallyCached = true },
            Message("gone", ContactChat, At.AddMinutes(1), "ended"),
            Message("loose", ContactChat, At.AddMinutes(2), "never linked"));
        await new EfWhatsAppStore(Factory(database)).RecordStagedMediaAsync("default",
            "shot", WhatsAppMediaKeys.KeyOf(new string('A', 64)), new string('A', 64), 1, At, CancellationToken.None);
        await LinkAsync(database, caseId, "shot", automatic: false);
        await LinkAsync(database, caseId, "gone", automatic: false, ended: true);
        var links = new EfWhatsAppCaseActionLinks(Factory(database));
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
        var shot = await MessageIdAsync(database, "shot");
        var occurrence = Guid.NewGuid();

        var read = await links.ReadAsync(caseId, shot, CancellationToken.None);
        Assert.NotNull(read!.StagedBlobKey);
        Assert.Null(read.PromotedCaseDocumentId);
        Assert.False(read.Revoked);
        Assert.Null(await links.ReadAsync(caseId, await MessageIdAsync(database, "gone"), CancellationToken.None));
        Assert.Null(await links.ReadAsync(caseId, await MessageIdAsync(database, "loose"), CancellationToken.None));
        Assert.Null(await links.ReadAsync(Guid.NewGuid(), shot, CancellationToken.None));

        await links.RecordFiledAsync(staff, caseId, shot, occurrence, "file-1", At, CancellationToken.None);
        await links.RecordFiledAsync(staff, caseId, shot, occurrence, "file-1", At, CancellationToken.None);
        Assert.Equal(occurrence, (await links.ReadAsync(caseId, shot, CancellationToken.None))!.PromotedCaseDocumentId);
        Assert.Equal(
            WhatsAppCaseLinkError.AlreadyRecorded,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordFiledAsync(
                staff, caseId, shot, Guid.NewGuid(), "file-2", At, CancellationToken.None))).Error);
        var goneId = await MessageIdAsync(database, "gone");
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() => links.RecordFiledAsync(
                staff, caseId, goneId, occurrence, "file-3", At, CancellationToken.None))).Error);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_media_filed'"));

    }

    [Fact]
    public async Task TheDefaultChatListLeavesOutPrivateAndCeInternalChatsAndAnAskedForCategoryShowsThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("a1", ContactChat, At, "one"),
            Message("b1", OtherChat, At.AddMinutes(1), "two"),
            Message("g1", GroupChat, At.AddMinutes(2), "three"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{ContactChat}'");
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'CE internal' WHERE ChatJid = N'{OtherChat}'");
        var reads = new EfWhatsAppReads(Factory(database));

        async Task<string[]> Names(string? category) =>
            [.. (await reads.ListChatsAsync(
                    new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, 50, WhatsAppContactFilter.Any, category),
                    CancellationToken.None)).Chats.Select(chat => chat.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["Oakwood group"], await Names(null));
        Assert.Equal(["A garage"], await Names("Private"));
        Assert.Equal(["Other garage"], await Names("CE internal"));
        Assert.Empty(await Names("Business"));
        Assert.Equal(["A garage", "Oakwood group", "Other garage"], await Names("All"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Business' WHERE ChatJid = N'{GroupChat}'");
        Assert.Equal(["Oakwood group"], await Names(null));
        Assert.Equal(["Oakwood group"], await Names("Business"));
    }

    [Fact]
    public async Task AContactsFeedCanBeNarrowedByRegistrationAndTheRegistrationIsAndedWithTheText()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var contact = await AddContactAsync(database, "Oakwood Repairs");
        await ApplyAsync(
            database,
            Message("fresh", ContactChat, At, "ours is the red one") with { FreshRegistrations = ["AB12 CDE"] },
            Message("quoted", ContactChat, At.AddHours(1), "and this") with { QuotedRegistrations = ["ab12-cde"] },
            Message("other", ContactChat, At.AddHours(2), "red one again") with { FreshRegistrations = ["XY34ZZZ"] },
            Message("none", ContactChat, At.AddHours(3), "red one, no plate"));
        await ConfirmChatAsync(database, ContactChat, contact, WhatsAppLinkStates.Confirmed);
        var reads = new EfWhatsAppReads(Factory(database));
        var page = new WhatsAppPage(null, null, 10);

        async Task<string[]> Ids(WhatsAppContactFeedFilter filter) =>
            [.. (await reads.ListFromContactAsync(contact, filter, page, CancellationToken.None))
                .Select(row => row.ProviderMessageId).Order(StringComparer.Ordinal)];

        Assert.Equal(["fresh", "quoted"], await Ids(new(null, null, null, "ab12 cde")));
        Assert.Equal(["fresh", "quoted"], await Ids(new(null, null, null, "AB12CDE")));
        Assert.Equal(["fresh"], await Ids(new(null, "red one", null, "ab12cde")));
        Assert.Equal(["other"], await Ids(new(null, null, null, "xy34")));
        Assert.Empty(await Ids(new(null, "no plate", null, "ab12cde")));
        Assert.Empty(await Ids(new(null, null, null, "ZZ99")));
        Assert.Equal(4, (await Ids(new(null, null, null, null))).Length);
    }

    [Fact]
    public async Task ACasesContactsAreItsPrincipalsOrganisationAndTheClaimSourceAndRepairerItNames()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 59);
        var source = await AddContactAsync(database, "Claims Co", "claim_source");
        var repairer = await AddContactAsync(database, "Oakwood Repairs");
        Guid principalOrganization;
        await using (var context = await database.CreateContextAsync())
        {
            principalOrganization = (await SeededPrincipals.QdosAsync(context)).OrganizationId;
            context.Add(new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case_completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = false,
                AcceptedAtUtc = At,
                Fields =
                [
                    Field(caseId, CaseDataFieldNames.ClaimSourceId, source),
                    Field(caseId, CaseDataFieldNames.RepairerId, repairer)
                ]
            });
            await context.SaveChangesAsync();
        }

        var reads = new EfWhatsAppReads(Factory(database));
        // Only a contact with a confirmed chat has a feed to read.
        Assert.Empty(await reads.ListCaseContactsAsync(caseId, CancellationToken.None));
        await ApplyAsync(database, Message("m1", ContactChat, At, "hello"));
        await ConfirmChatAsync(database, GroupChat, source, WhatsAppLinkStates.Suggested);
        await ConfirmChatAsync(database, ContactChat, repairer, WhatsAppLinkStates.Confirmed);
        Assert.Equal(repairer, Assert.Single(await reads.ListCaseContactsAsync(caseId, CancellationToken.None)).OrganizationId);
        await database.ExecuteAsync("UPDATE WhatsAppChatContactLinks SET State = N'Confirmed'");
        await ConfirmChatAsync(database, OtherChat, principalOrganization, WhatsAppLinkStates.Confirmed);
        var contacts = await reads.ListCaseContactsAsync(caseId, CancellationToken.None);

        Assert.Equal(["principal", "claim_source", "repairer"], contacts.Select(item => item.Role).ToArray());
        Assert.Equal([principalOrganization, source, repairer], contacts.Select(item => item.OrganizationId).ToArray());
        Assert.Equal(["Claims Co", "Oakwood Repairs"], contacts.Skip(1).Select(item => item.Name).ToArray());
        Assert.Empty(await reads.ListCaseContactsAsync(Guid.NewGuid(), CancellationToken.None));

        var bare = await SeedCaseAsync(database, 60);
        Assert.Equal("principal", Assert.Single(await reads.ListCaseContactsAsync(bare, CancellationToken.None)).Role);
    }

    private static CaseDataFieldEntity Field(Guid workId, string name, Guid organizationId) => new()
    {
        WorkId = workId,
        FieldName = name,
        ValueKind = "fact",
        ValueType = "text",
        Value = organizationId.ToString("D"),
        SourceKind = "intake_evidence",
        SourceIdentity = "whatsapp-test",
        SourceLabel = "Test",
        PolicyKey = "test",
        PolicyVersion = 1
    };

    [Fact]
    public async Task AChatsContactChipsAreConfirmedFirstThenByEvidenceThenByName()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Message("o1", OtherChat, At, "hello"));
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Zed Confirmed"), WhatsAppLinkStates.Confirmed);
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Zulu Mail"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=mail");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Alpha Name"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=name_only");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Mike Messages"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=messages");
        await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Bravo Details"), WhatsAppLinkStates.Suggested, WhatsAppLinkEvidence.Audit, "audit=contact_details");
        var reads = new EfWhatsAppReads(Factory(database));

        var chat = Assert.Single(
            (await reads.ListChatsAsync(new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, 50), CancellationToken.None)).Chats,
            item => item.Name == "Other garage");

        Assert.Equal(
            ["Zed Confirmed", "Bravo Details", "Zulu Mail", "Mike Messages", "Alpha Name"],
            chat.Contacts.Select(item => item.ContactName).ToArray());
    }


    [Fact]
    public async Task AWindowIsTheMessageAndItsNeighboursInItsOwnChatOldestFirst()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("w1", ContactChat, At, "one"),
            Message("w2", ContactChat, At.AddMinutes(1), "two"),
            Message("w3", ContactChat, At.AddMinutes(2), "three"),
            Message("w4", ContactChat, At.AddMinutes(3), "four"),
            Message("w5", ContactChat, At.AddMinutes(4), "five"),
            Message("x1", OtherChat, At.AddMinutes(2), "elsewhere"));
        var reads = new EfWhatsAppReads(Factory(database));
        var middle = await MessageIdAsync(database, "w3");

        var window = await reads.ReadWindowAsync(middle, 2, 1, CancellationToken.None);

        Assert.Equal(middle, window!.TargetMessageId);
        Assert.Equal("A garage", window.ChatName);
        Assert.Equal(4, window.Messages.Count);
        Assert.Equal(
            window.Messages.OrderBy(item => item.Message.TimestampUtc).Select(item => item.Message.MessageId).ToArray(),
            window.Messages.Select(item => item.Message.MessageId).ToArray());
        Assert.Contains(window.Messages, item => item.Message.MessageId == middle);
        Assert.Equal(
            ["one", "two", "three", "four"],
            window.Messages.Select(item => item.Message.Body!).ToArray());

        var alone = await reads.ReadWindowAsync(middle, 0, 0, CancellationToken.None);
        Assert.Equal(middle, Assert.Single(alone!.Messages).Message.MessageId);
        var wide = await reads.ReadWindowAsync(middle, 20, 20, CancellationToken.None);
        Assert.Equal(5, wide!.Messages.Count);
        Assert.Equal("one", wide.Messages[0].Message.Body);
        Assert.Equal("five", wide.Messages[^1].Message.Body);
        Assert.Null(await reads.ReadWindowAsync(Guid.NewGuid(), 5, 5, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyAnUndecidedUnlinkedMessageIsMarkedAndADecisionIsNeverOverwritten()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 52);
        await ApplyAsync(
            database,
            Message("t1", ContactChat, At, "Morning"),
            Message("t2", ContactChat, At.AddMinutes(1), "Cheers"),
            Message("t3", ContactChat, At.AddMinutes(2), "About the Fiesta"));
        await LinkAsync(database, caseId, "t3", automatic: false);
        var store = new EfWhatsAppTriageStore(Factory(database));
        var ids = new[]
        {
            await MessageIdAsync(database, "t1"),
            await MessageIdAsync(database, "t2"),
            await MessageIdAsync(database, "t3"),
            Guid.NewGuid()
        };
        var actor = ActionActor.Automation("grant-1");

        var first = await store.MarkAsync(
            new(actor, ids, WhatsAppTriageDecision.NoCaseNeeded, "Chatter.", "mcp:mark-1"),
            At.AddHours(1),
            CancellationToken.None);

        Assert.Equal(
            [
                WhatsAppMarkOutcome.Marked,
                WhatsAppMarkOutcome.Marked,
                WhatsAppMarkOutcome.StandsLinked,
                WhatsAppMarkOutcome.NotFound
            ],
            first.Select(item => item.Outcome).ToArray());
        Assert.Equal(
            ["NoCaseNeeded", "NoCaseNeeded", "Undecided"],
            await Task.WhenAll(ids.Take(3).Select(id => database.ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{id:D}'"))));
        Assert.Equal(
            "grant-1",
            await database.ScalarAsync<string>(
                $"SELECT TriageDecidedByActor FROM RetainedWhatsAppMessages WHERE Id = '{ids[0]:D}'"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_marked' AND CorrelationId = N'mcp:mark-1'"));

        // Again the same way changes nothing; the other way never overwrites.
        var same = await store.MarkAsync(
            new(actor, [ids[0]], WhatsAppTriageDecision.NoCaseNeeded, null, "mcp:mark-2"), At.AddHours(2), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.AlreadyMarked, Assert.Single(same).Outcome);
        var other = await store.MarkAsync(
            new(actor, [ids[0]], WhatsAppTriageDecision.PrePegasusCase, null, "mcp:mark-3"), At.AddHours(2), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.AlreadyDecided, Assert.Single(other).Outcome);
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'whatsapp_message' AND EventKind = N'whatsapp_message_marked'"));

        // A message whose link staff ended is undecided with no standing link: it may be marked.
        await using (var context = await database.CreateContextAsync())
        {
            var link = await context.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
            link.UnlinkedAtUtc = At.AddHours(3);
            link.UnlinkedByActor = "staff-1";
            await context.SaveChangesAsync();
        }

        var afterUnlink = await store.MarkAsync(
            new(actor, [ids[2]], WhatsAppTriageDecision.PrePegasusCase, null, "mcp:mark-4"), At.AddHours(4), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.Marked, Assert.Single(afterUnlink).Outcome);

        // Marked chatter no longer needs a Case. Only the completed-merge
        // pass sees these messages. An ended link is final for both passes.
        var reads = new EfWhatsAppReads(Factory(database));
        Assert.Equal(0, (await reads.ListChatsAsync(
            new(WhatsAppChatScope.NeedsCase, null, 0, 10), CancellationToken.None)).Total);
        var associations = new EfWhatsAppCaseAssociationStore(Factory(database));
        var page = await associations.ListUnlinkedAsync(null, 10, CancellationToken.None);
        Assert.Equal([ids[0], ids[1]], page.Select(item => item.MessageId));
        Assert.Null(await associations.ReadEvidenceAsync(ids[0], CancellationToken.None));
    }

    /// <summary>
    /// The Image Source of a record's photographs, read by the member token a
    /// message keeps as soon as its burst was submitted: the chat, who sent,
    /// the confirmed contacts, and the Principals they suggest. A chat
    /// confirmed to a Principal's organisation names the one active Principal
    /// behind it; the read needs no receipt link on the message.
    /// </summary>
    [Fact]
    public async Task AnImageSourceIsReadByMemberTokenBeforeTheReceiptLinkAndAPrincipalChatNamesItsPrincipal()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("s1", ContactChat, At, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("s2", ContactChat, At.AddSeconds(5), null) with { SenderDisplayName = "Sam", MessageType = "image" });
        // The burst's member tokens as production names them: the first message's
        // group token and its sibling's, both marked on the messages.
        var first = await MessageIdAsync(database, "s1");
        var tokens = new[] { WhatsAppBurstIntake.GroupToken(first), WhatsAppBurstIntake.MemberToken(first, 1) };
        await MarkTokenAsync(database, "s1", tokens[0]);
        await MarkTokenAsync(database, "s2", tokens[1]);
        await using (var context = await database.CreateContextAsync())
        {
            var qdos = await SeededPrincipals.QdosAsync(context);
            await ConfirmChatAsync(database, ContactChat, qdos.OrganizationId, WhatsAppLinkStates.Confirmed);
        }

        var reads = new EfImageIntakeSourceReads(Factory(database));
        var source = await reads.ReadAsync(tokens, CancellationToken.None);

        Assert.NotNull(source);
        Assert.Equal("A garage", source.ChatName);
        Assert.Equal(["Sam"], source.Senders.ToArray());
        var contact = Assert.Single(source.Contacts);
        Assert.Equal(ContactRole.Principal, contact.Role);
        Assert.Equal("QDOS", Assert.Single(contact.Principals).Code);
        Assert.Equal("QDOS", Assert.Single(source.SuggestedPrincipals).Code);
        Assert.Equal(contact.Principals[0].Id, source.PrincipalToRecord!.Id);

        // The receipt link is not needed: nothing was written to the message but its token.
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IntakeReceiptId IS NOT NULL"));
        Assert.Null(await reads.ReadAsync(["wa-token-none"], CancellationToken.None));
        Assert.Null(await reads.ReadAsync([], CancellationToken.None));
    }

    /// <summary>
    /// A chat confirmed to a Claim Source or Repairer suggests the Principals
    /// the contact is linked to and records nothing; a chat with no confirmed
    /// contact shows its chat and sender alone.
    /// </summary>
    [Fact]
    public async Task AClaimSourceChatAdvisesItsLinkedPrincipalsAndAnUnlinkedChatAdvisesNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("c1", OtherChat, At, null) with { SenderDisplayName = "Pat", MessageType = "image" },
            Message("g1", GroupChat, At, null) with { SenderDisplayName = "Anonymous", SenderPhoneNormalized = "+447700900555", MessageType = "image" });
        var claimSourceToken = WhatsAppBurstIntake.GroupToken(await MessageIdAsync(database, "c1"));
        var groupToken = WhatsAppBurstIntake.GroupToken(await MessageIdAsync(database, "g1"));
        await MarkTokenAsync(database, "c1", claimSourceToken);
        await MarkTokenAsync(database, "g1", groupToken);
        await using (var context = await database.CreateContextAsync())
        {
            var qdos = await SeededPrincipals.QdosAsync(context);
            var insurer = await AddContactAsync(database, "Hallam Claims", "claim_source");
            context.Add(new ContactPrincipalLinkEntity { PrincipalId = qdos.Id, OrganizationId = insurer });
            await context.SaveChangesAsync();
            await ConfirmChatAsync(database, OtherChat, insurer, WhatsAppLinkStates.Confirmed);
            await ConfirmChatAsync(database, OtherChat, await AddContactAsync(database, "Zed Confirmed", "repairer"), WhatsAppLinkStates.Confirmed);
        }

        var reads = new EfImageIntakeSourceReads(Factory(database));
        var claimSourceChat = await reads.ReadAsync([claimSourceToken], CancellationToken.None);
        var group = await reads.ReadAsync([groupToken], CancellationToken.None);

        Assert.NotNull(claimSourceChat);
        Assert.Equal("Other garage", claimSourceChat.ChatName);
        Assert.Equal(["Hallam Claims", "Zed Confirmed"], claimSourceChat.Contacts.Select(contact => contact.Name).ToArray());
        Assert.Equal(ContactRole.ClaimSource, claimSourceChat.Contacts[0].Role);
        Assert.Equal(ContactRole.Repairer, claimSourceChat.Contacts[1].Role);
        Assert.Equal(["QDOS"], claimSourceChat.SuggestedPrincipals.Select(principal => principal.Code).ToArray());
        Assert.Null(claimSourceChat.PrincipalToRecord);

        Assert.NotNull(group);
        Assert.Equal("Oakwood group", group.ChatName);
        Assert.Empty(group.Contacts);
        Assert.Empty(group.SuggestedPrincipals);
        Assert.Null(group.PrincipalToRecord);
        Assert.Equal(["Anonymous"], group.Senders.ToArray());
    }

    [Fact]
    public async Task ReadImageOriginFindsChatRegistrationsWithinBurstPlusFifteenMinutesOnly()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var burstStart = At;
        var burstEnd = At.AddMinutes(4);
        await ApplyAsync(
            database,
            Message("before-out", ContactChat, burstStart.AddMinutes(-16), "Too early EF56 GHJ") with { SenderDisplayName = "Sam" },
            Message("before-in", ContactChat, burstStart.AddMinutes(-15), "Vehicle is AB12 CDE") with { SenderDisplayName = "Sam" },
            Message("b1", ContactChat, burstStart, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("revoked-in", ContactChat, burstStart.AddMinutes(2), "Deleted ZZ99 ZZZ") with { SenderDisplayName = "Sam", RevokedAtUtc = burstStart.AddMinutes(3) },
            Message("b2", ContactChat, burstEnd, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("after-in", ContactChat, burstEnd.AddMinutes(15), "Confirming XY34 ZZZ") with { SenderDisplayName = "Alex" },
            Message("after-out", ContactChat, burstEnd.AddMinutes(16), "Too late MN78 PQR") with { SenderDisplayName = "Alex" });
        var first = await MessageIdAsync(database, "b1");
        var tokens = new[] { WhatsAppBurstIntake.GroupToken(first), WhatsAppBurstIntake.MemberToken(first, 1) };
        await MarkTokenAsync(database, "b1", tokens[0]);
        await MarkTokenAsync(database, "b2", tokens[1]);

        var reads = new EfImageIntakeSourceReads(Factory(database));
        var withoutWindow = await reads.ReadAsync(tokens, CancellationToken.None);
        Assert.NotNull(withoutWindow);
        Assert.Empty(withoutWindow.ChatRegistrations);
        Assert.Empty(withoutWindow.RegistrationMessages);

        var source = await reads.ReadAsync(tokens, CancellationToken.None, includeRegistrationMessages: true);

        Assert.NotNull(source);
        Assert.Equal(["AB12CDE", "XY34ZZZ"], source.ChatRegistrations.ToArray());
        Assert.Null(source.SingleChatRegistration);
        Assert.Equal(2, source.RegistrationMessages.Count);
        Assert.Equal("Sam", source.RegistrationMessages[0].Sender);
        Assert.Equal("Vehicle is AB12 CDE", source.RegistrationMessages[0].Text);
        Assert.Equal(["AB12CDE"], source.RegistrationMessages[0].Registrations.ToArray());
        Assert.Equal("Alex", source.RegistrationMessages[1].Sender);
        Assert.Equal("Confirming XY34 ZZZ", source.RegistrationMessages[1].Text);
        Assert.Equal(["XY34ZZZ"], source.RegistrationMessages[1].Registrations.ToArray());
    }

    [Fact]
    public async Task ReadImageOriginMeasuresTheWindowFromTheLastReceivedImageWithZeroOrPartialMarks()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstAt = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);
        var secondAt = firstAt.AddSeconds(25);
        await ApplyAsync(
            database,
            Message("img-1", ContactChat, firstAt, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("img-2", ContactChat, secondAt, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("reg-in", ContactChat, firstAt.AddMinutes(15).AddSeconds(10), "Vehicle is AB12 CDE") with { SenderDisplayName = "Sam" },
            Message("reg-out", ContactChat, secondAt.AddMinutes(15).AddSeconds(1), "Different car ZZ99 ZZZ") with { SenderDisplayName = "Sam" });
        var firstId = await MessageIdAsync(database, "img-1");
        var tokens = new[] { WhatsAppBurstIntake.GroupToken(firstId), WhatsAppBurstIntake.MemberToken(firstId, 1) };
        await AddWhatsAppReceiptAsync(database, tokens[0], firstAt);
        await AddWhatsAppReceiptAsync(database, tokens[1], secondAt);

        var reads = new EfImageIntakeSourceReads(Factory(database));

        // Zero marks: includeRegistrationMessages=false stays empty; true measures from the last received image (10:00:25).
        var withoutWindow = await reads.ReadAsync(tokens, CancellationToken.None);
        Assert.NotNull(withoutWindow);
        Assert.Empty(withoutWindow.ChatRegistrations);
        Assert.Empty(withoutWindow.RegistrationMessages);

        var zeroMarks = await reads.ReadAsync(tokens, CancellationToken.None, includeRegistrationMessages: true);
        Assert.NotNull(zeroMarks);
        Assert.Equal(["AB12CDE"], zeroMarks.ChatRegistrations.ToArray());
        Assert.Equal("AB12CDE", zeroMarks.SingleChatRegistration);
        Assert.Equal("Vehicle is AB12 CDE", Assert.Single(zeroMarks.RegistrationMessages).Text);

        // Partial marks (first message marked, second unmarked): still measures from 10:00:25.
        await MarkTokenAsync(database, "img-1", tokens[0]);
        var partialMarks = await reads.ReadAsync(tokens, CancellationToken.None, includeRegistrationMessages: true);
        Assert.NotNull(partialMarks);
        Assert.Equal(["AB12CDE"], partialMarks.ChatRegistrations.ToArray());
        Assert.Equal("Vehicle is AB12 CDE", Assert.Single(partialMarks.RegistrationMessages).Text);

        // Canonical burst requires a kept, unrevoked first row even if the second member is marked.
        await MarkTokenAsync(database, "img-2", tokens[1]);
        await database.ExecuteAsync($"UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = '{secondAt.AddMinutes(1):O}' WHERE Id = '{firstId:D}'");
        Assert.Null(await reads.ReadAsync(tokens, CancellationToken.None, includeRegistrationMessages: true));
    }

    private static async Task AddWhatsAppReceiptAsync(
        LocalDbTestDatabase database,
        string token,
        DateTimeOffset receivedAtUtc)
    {
        await using var context = await database.CreateContextAsync();
        context.Add(new IntakeReceiptEntity
        {
            Id = Guid.NewGuid(),
            SourceFileName = "photo.jpg",
            MediaType = "image/jpeg",
            SourceLength = 1,
            SourceHash = new string('1', 64),
            SourceChannel = "whatsapp",
            ExternalReceiptToken = token,
            ReceivedAtUtc = receivedAtUtc,
            ProcessedAtUtc = receivedAtUtc,
            SourceReaderKey = "whatsapp-window-test",
            SourceReaderVersion = "1",
            Version = 0,
            Decision = "needs_sorting",
            DecisionReason = "Test fixture",
            EvidenceJson = "[]",
            FieldsJson = "[]",
            OcrCandidatesJson = "[]"
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// A burst published but not yet marked is read through the first message
    /// the token names by its id; a first message revoked, or never kept, names
    /// no chat.
    /// </summary>
    [Fact]
    public async Task ASourceIsReadThroughTheFirstMessageOfAnUnmarkedBurstAndNotThroughARevokedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("u1", ContactChat, At, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("u2", OtherChat, At, null) with { SenderDisplayName = "Pat", MessageType = "image" });
        var first = await MessageIdAsync(database, "u1");
        var revoked = await MessageIdAsync(database, "u2");
        await database.ExecuteAsync($"UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = '{At.AddMinutes(1):O}' WHERE Id = '{revoked:D}'");
        await using (var context = await database.CreateContextAsync())
        {
            var qdos = await SeededPrincipals.QdosAsync(context);
            await ConfirmChatAsync(database, ContactChat, qdos.OrganizationId, WhatsAppLinkStates.Confirmed);
            await ConfirmChatAsync(database, OtherChat, qdos.OrganizationId, WhatsAppLinkStates.Confirmed);
        }

        var reads = new EfImageIntakeSourceReads(Factory(database));

        // Published but not yet marked: every member token names the same first
        // message by its id, so the chat and the sender are read without a mark.
        var unmarked = await reads.ReadAsync(
            [WhatsAppBurstIntake.GroupToken(first), WhatsAppBurstIntake.MemberToken(first, 1)], CancellationToken.None);
        Assert.NotNull(unmarked);
        Assert.Equal("A garage", unmarked.ChatName);
        Assert.Equal(["Sam"], unmarked.Senders.ToArray());
        Assert.Equal("QDOS", Assert.Single(unmarked.SuggestedPrincipals).Code);
        Assert.Equal(
            0,
            await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey IS NOT NULL"));

        // A first message revoked names no chat; neither does a token whose first message never existed.
        Assert.Null(await reads.ReadAsync([WhatsAppBurstIntake.GroupToken(revoked)], CancellationToken.None));
        Assert.Null(await reads.ReadAsync([WhatsAppBurstIntake.GroupToken(Guid.NewGuid())], CancellationToken.None));
    }

    /// <summary>
    /// The first message anchors a token: marked and then revoked, or pruned
    /// while a marked sibling survives, it names no chat; the sibling alone is
    /// no evidence, and a living first message still names its chat.
    /// </summary>
    [Fact]
    public async Task AFirstMessageRevokedAfterItsMarkOrPrunedBesideASurvivingSiblingNamesNoChat()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Message("f-revoked", ContactChat, At, null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("s-revoked", ContactChat, At.AddSeconds(5), null) with { SenderDisplayName = "Sam", MessageType = "image" },
            Message("s-pruned", OtherChat, At, null) with { SenderDisplayName = "Pat", MessageType = "image" },
            Message("f-alive", GroupChat, At, null) with { SenderDisplayName = "Sid", MessageType = "image" },
            Message("s-alive", GroupChat, At.AddSeconds(5), null) with { SenderDisplayName = "Sid", MessageType = "image" });
        var revokedFirst = await MessageIdAsync(database, "f-revoked");
        var prunedFirst = Guid.NewGuid();
        var aliveFirst = await MessageIdAsync(database, "f-alive");
        var aliveSibling = await MessageIdAsync(database, "s-alive");
        await using (var context = await database.CreateContextAsync())
        {
            var qdos = await SeededPrincipals.QdosAsync(context);
            foreach (var jid in new[] { ContactChat, OtherChat, GroupChat })
            {
                await ConfirmChatAsync(database, jid, qdos.OrganizationId, WhatsAppLinkStates.Confirmed);
            }
        }

        // Marked, then revoked: the first message itself is marked before it is revoked.
        await MarkTokenAsync(database, "f-revoked", WhatsAppBurstIntake.GroupToken(revokedFirst));
        await MarkTokenAsync(database, "s-revoked", WhatsAppBurstIntake.MemberToken(revokedFirst, 1));
        await database.ExecuteAsync($"UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = '{At.AddMinutes(1):O}' WHERE Id = '{revokedFirst:D}'");
        // Pruned: no row ever carried the first message's id, but a marked sibling does.
        await MarkTokenAsync(database, "s-pruned", WhatsAppBurstIntake.MemberToken(prunedFirst, 1));
        // Alive: the first message and its sibling are both marked.
        await MarkTokenAsync(database, "f-alive", WhatsAppBurstIntake.GroupToken(aliveFirst));
        await MarkTokenAsync(database, "s-alive", WhatsAppBurstIntake.MemberToken(aliveFirst, 1));
        var reads = new EfImageIntakeSourceReads(Factory(database));

        Assert.Null(await reads.ReadAsync([WhatsAppBurstIntake.GroupToken(revokedFirst)], CancellationToken.None));
        Assert.Null(await reads.ReadAsync([WhatsAppBurstIntake.MemberToken(revokedFirst, 1)], CancellationToken.None));
        Assert.Null(await reads.ReadAsync([WhatsAppBurstIntake.GroupToken(prunedFirst), WhatsAppBurstIntake.MemberToken(prunedFirst, 1)], CancellationToken.None));

        var alive = await reads.ReadAsync([WhatsAppBurstIntake.GroupToken(aliveFirst), WhatsAppBurstIntake.MemberToken(aliveFirst, 1)], CancellationToken.None);
        Assert.NotNull(alive);
        Assert.Equal("Oakwood group", alive.ChatName);
        Assert.Equal(["Sid"], alive.Senders.ToArray());
        Assert.Equal("QDOS", alive.PrincipalToRecord!.Code);
    }

    private static Task MarkTokenAsync(LocalDbTestDatabase database, string providerMessageId, string token) =>
        database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{token}' WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task<WhatsAppLinkError> ErrorAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<WhatsAppLinkException>(action)).Error;

    private static PooledDbContextFactory<PegasusDbContext> Factory(LocalDbTestDatabase database) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);

    /// <summary>
    /// The listing by when Pegasus kept a message: after is exclusive, until
    /// inclusive, newest first by sent time, so a message a reader delivered
    /// late is among those of the time it was kept. A hidden chat's messages
    /// and the types no Case is about are left out, and the message filter
    /// applies as on a chat's own messages.
    /// </summary>
    [Fact]
    public async Task TheListingByWhenAMessageWasKeptReadsTheWindowOfTheShownChats()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var after = At.AddHours(4);
        var until = At.AddHours(5);
        await ApplyRetainedAsync(database, after, Message("at-after", ContactChat, At.AddMinutes(5), "at after"));
        await ApplyRetainedAsync(
            database,
            after.AddTicks(1),
            Message("inside", ContactChat, At.AddMinutes(4), "inside"),
            Message("inside-call", ContactChat, At.AddMinutes(6), null) with { MessageType = "call_log" },
            Message("inside-hidden", GroupChat, At.AddMinutes(7), "hidden"));
        // Sent first and kept last: the reader delivered it late.
        await ApplyRetainedAsync(database, until, Message("late", OtherChat, At, "late"));
        await ApplyRetainedAsync(database, until.AddTicks(1), Message("past", ContactChat, At.AddMinutes(3), "past"));
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{GroupChat}'");
        var reads = new EfWhatsAppReads(Factory(database));

        var window = await reads.ListRetainedAsync(new(null, null, 20), after, until, CancellationToken.None);
        Assert.Equal(["inside", "late"], window.Select(row => row.ProviderMessageId).ToArray());
        Assert.Equal(after.AddTicks(1), window[0].RetainedAtUtc);
        Assert.Equal(until, window[1].RetainedAtUtc);

        var open = await reads.ListRetainedAsync(new(null, null, 20), after, null, CancellationToken.None);
        Assert.Equal(["inside", "past", "late"], open.Select(row => row.ProviderMessageId).ToArray());

        var first = Assert.Single(await reads.ListRetainedAsync(new(null, null, 1), after, until, CancellationToken.None));
        var second = await reads.ListRetainedAsync(
            new(first.TimestampUtc, first.MessageId, 1), after, until, CancellationToken.None);
        Assert.Equal("late", Assert.Single(second).ProviderMessageId);

        var filtered = new WhatsAppPage(null, null, 20)
        {
            MessageFilter = new(WhatsAppMessageDirection.Inbound, UnreadOnly: false, UntilUtc: At.AddMinutes(1))
        };
        Assert.Equal(
            "late",
            Assert.Single(await reads.ListRetainedAsync(filtered, after, until, CancellationToken.None)).ProviderMessageId);

        // Every other listing reads the same row, so each says when the message was kept.
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{OtherChat}'");
        Assert.Equal(
            until,
            Assert.Single(await reads.ListThreadAsync(chatId, WhatsAppPage.Newest, CancellationToken.None)).Message.RetainedAtUtc);
    }

    private static async Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        await ApplyRetainedAsync(database, At, messages);

    private static async Task ApplyRetainedAsync(LocalDbTestDatabase database, DateTimeOffset retainedAt, params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, retainedAt,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, retainedAt, 1),
                null,
                [
                    new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(OtherChat, "Other garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(GroupChat, "Oakwood group", true, null, null, null, null, null, false, At, 0, 0, null, false, false)
                ],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            retainedAt,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string? body) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task LinkAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        string providerMessageId,
        bool automatic,
        bool ended = false,
        Guid? promotedDocument = null)
    {
        var messageId = await MessageIdAsync(database, providerMessageId);
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = automatic ? EfWhatsAppCaseAssociationStore.SystemActorId : "staff-1",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = "key-" + providerMessageId,
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? "staff-1" : null,
            UnlinkReason = ended ? "wrong Case" : null,
            PromotedCaseDocumentId = promotedDocument
        });
        await context.SaveChangesAsync();
    }

    private static async Task LinkedAtAsync(LocalDbTestDatabase database, string providerMessageId, DateTimeOffset at)
    {
        var messageId = await MessageIdAsync(database, providerMessageId);
        await using var context = await database.CreateContextAsync();
        await context.Set<WhatsAppMessageCaseLinkEntity>()
            .Where(link => link.MessageId == messageId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.LinkedAtUtc, at));
    }

    private static async Task<Guid> AddContactAsync(LocalDbTestDatabase database, string name, string role = "repairer")
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = role, Id = id, Name = name, Active = true, Version = 0 });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task ConfirmChatAsync(
        LocalDbTestDatabase database,
        string chatJid,
        Guid organizationId,
        string state,
        string evidenceKind = WhatsAppLinkEvidence.Staff,
        string? evidenceSummary = null)
    {
        var chatId = await database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{chatJid}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(),
            ChatId = chatId,
            OrganizationId = organizationId,
            State = state,
            EvidenceKind = evidenceKind,
            EvidenceSummary = evidenceSummary,
            CreatedAtUtc = At,
            OperationKey = "chat-" + chatJid + "-" + organizationId.ToString("N"),
            Version = 1
        });
        await context.SaveChangesAsync();
    }

    /// <summary>A QDOS Case with no workflow: enough to be named on a link.</summary>
    private static async Task<Guid> SeedCaseAsync(LocalDbTestDatabase database, int sequence)
    {
        await using var context = await database.CreateContextAsync();
        var principal = await SeededPrincipals.QdosAsync(context);
        var id = Guid.NewGuid();
        context.Add(new CaseEntity
        {
            Id = id,
            PrincipalId = principal.Id,
            SequenceLineageId = principal.SequenceLineageId,
            Year = 2031,
            Sequence = sequence,
            Reference = $"QDOS31{sequence:000}",
            Type = "inspection",
            InitialState = "NotReady",
            CustodyState = "confirmed",
            CreatedAtUtc = At,
            ConcurrencyToken = Guid.NewGuid()
        });
        await context.SaveChangesAsync();
        return id;
    }
}
