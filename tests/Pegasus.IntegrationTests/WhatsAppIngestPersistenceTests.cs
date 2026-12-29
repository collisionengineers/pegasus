using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.WhatsApp;

namespace Pegasus.IntegrationTests;

/// <summary>
/// What the reader's batches do to the WhatsApp tables, and what the hourly
/// purge may delete from them, against a real database.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppIngestPersistenceTests
{
    private const string GroupJid = "120363043077428456@g.us";
    private const string OtherChatJid = "447700900009@s.whatsapp.net";
    private const string MemberOne = "447700900001@s.whatsapp.net";
    private const string MemberTwo = "447700900002@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly WhatsAppOwnNumbers OwnNumbers = new("07700 900123;07700 900124".Split(';'));

    [Fact]
    public async Task ADeadlockWritingABatchIsRetried()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var deadlock = new DeadlockOnceCommandInterceptor("INSERT INTO [WhatsAppChats]") { Armed = true };
        var options = new DbContextOptionsBuilder<PegasusDbContext>();
        PegasusSqlServer.Configure(options, database.ConnectionString);
        options.AddInterceptors(deadlock);
        var store = new EfWhatsAppStore(new PooledDbContextFactory<PegasusDbContext>(options.Options));
        var result = await store.ApplyBatchAsync("default", Batch(messages: [Message("deadlock", GroupJid)]),
            OwnNumbers, At, CancellationToken.None);
        Assert.Equal(1, deadlock.Thrown);
        Assert.Equal(new WhatsAppApplyResult(1, 0), result);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task ABatchStoresItsDirectoryMessagesReceiptsAndRosterAndTheSameBatchAgainStoresNothingNew()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var batch = Batch(
            chats: [Chat(GroupJid, "Garage group", isGroup: true), Chat(OtherChatJid, "Garage owner")],
            participants: [Roster(GroupJid, replace: true, MemberOne, MemberTwo)],
            messages:
            [
                Message("m-1", GroupJid, fromMe: true, at: At.AddMinutes(-3)),
                Message("m-2", GroupJid, senderPhone: "447700900123", at: At.AddMinutes(-2)),
                Message("m-3", OtherChatJid, senderPhone: "447700900555", at: At.AddMinutes(-1))
            ],
            receipts: [new("m-1", MemberOne, "Member", At.AddMinutes(-2), null, null)],
            identities: [new("1234@lid", "447700900001@s.whatsapp.net", "447700900001", "Member", null, null, true)]);

        var first = await store.ApplyBatchAsync("default", batch, OwnNumbers, At, CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(3, 0), first);
        var replay = await store.ApplyBatchAsync("default", batch, OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(0, 0), replay);

        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChats"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppGroupParticipants"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppIdentityMappings"));
        // The message the office account sent, and the one from a configured number, are Collision Engineers'.
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsCollisionEngineersSender = 1"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsCollisionEngineersSender = 0 AND ProviderMessageId = N'm-3'"));
        // The replay changed nothing it had stored: versions stay at 1.
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE Version <> 1"));
    }

    [Fact]
    public async Task APhotographsHdCopyAndAnAlbumsOwnMessageAreNotStored()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var first = await store.ApplyBatchAsync("default",
            Batch(
                chats: [Chat(GroupJid, "Garage group", isGroup: true), Chat(OtherChatJid, "Garage owner")],
                messages:
                [
                    Message("album", GroupJid, body: null, type: "album"),
                    Message("album-1", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "album" },
                    Message("album-2", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "album" },
                    // The HD copy of a picture sent in the same batch.
                    Message("album-1-hd", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "album-1" },
                    // A picture of another chat, and a message of another type, that name a picture are kept.
                    Message("elsewhere", OtherChatJid, body: null, type: "image") with { ParentAlbumMessageKey = "album-2" },
                    Message("words", GroupJid) with { ParentAlbumMessageKey = "album-2" }
                ],
                receipts: [new("album-1-hd", MemberOne, "Member", At, null, null)]),
            OwnNumbers, At, CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(4, 0), first);

        // The HD copy of a picture Pegasus already holds.
        var later = await store.ApplyBatchAsync("default",
            Batch(messages:
            [
                Message("album-2-hd", GroupJid, body: null, type: "image", fileHash: "hd-hash", cached: true)
                    with { ParentAlbumMessageKey = "album-2" }
            ]),
            OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(0, 0), later);

        Assert.Equal(
            "album-1,album-2,elsewhere,words",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));
        Assert.Equal(4, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReaderObservations"));
    }

    [Fact]
    public async Task ThePurgeDeletesAnHdCopyAndAnAlbumsOwnMessageItStillHoldsWhateverTheirAge()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        // Each HD copy reached Pegasus a batch ahead of its standard copy, so it was stored.
        await store.ApplyBatchAsync("default",
            Batch(
                chats: [Chat(GroupJid, "Garage group", isGroup: true), Chat(OtherChatJid, "Garage owner")],
                messages:
                [
                    Message("hd", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "standard" },
                    Message("hd-linked", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "standard" },
                    Message("held-album", GroupJid, body: null),
                    Message("album-picture", GroupJid, body: null, type: "image") with { ParentAlbumMessageKey = "held-album" },
                    Message("other-chat", OtherChatJid, body: null, type: "image") with { ParentAlbumMessageKey = "standard" },
                    Message("words", GroupJid) with { ParentAlbumMessageKey = "standard" }
                ]),
            OwnNumbers, At, CancellationToken.None);
        await store.ApplyBatchAsync("default",
            Batch(messages: [Message("standard", GroupJid, body: null, type: "image")]),
            OwnNumbers, At, CancellationToken.None);
        var hdKey = WhatsAppMediaKeys.KeyOf(new string('C', 64));
        await database.ExecuteAsync(
            $"""
            UPDATE RetainedWhatsAppMessages SET MessageType = N'album' WHERE ProviderMessageId = N'held-album';
            UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{hdKey}' WHERE ProviderMessageId = N'hd';
            """);
        var (caseId, _) = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            var linked = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.ProviderMessageId == "hd-linked");
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = linked.Id, CaseId = caseId, LinkedByActor = "test", LinkedAtUtc = At,
                LinkReason = "test", OperationKey = "hd-purge-test"
            });
            await context.SaveChangesAsync();
        }

        // Nothing here is old enough to expire.
        var purged = await store.PurgeExpiredAsync(At.AddDays(-14), 500, CancellationToken.None);

        Assert.Equal(2, purged.DeletedMessages);
        Assert.Equal(hdKey, Assert.Single(purged.UnreferencedMediaKeys));
        // Kept: the standard copy, an album's picture, the HD copy a Case link names, and what only looks alike.
        Assert.Equal(
            "album-picture,hd-linked,other-chat,standard,words",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task ThreeReadersConcurrentlyRetainOneMessageAndKeepSeparateObservations()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var batch = Batch(messages: [Message("shared-reader-message", GroupJid)]);
        await Task.WhenAll(
            store.ApplyBatchAsync("first", batch, OwnNumbers, At, CancellationToken.None),
            store.ApplyBatchAsync("second", batch, OwnNumbers, At.AddSeconds(2), CancellationToken.None),
            store.ApplyBatchAsync("third", batch, OwnNumbers, At.AddSeconds(5), CancellationToken.None));
        await store.ApplyBatchAsync("first", batch, OwnNumbers, At.AddSeconds(10), CancellationToken.None);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReaderObservations"));
        await store.ApplyBatchAsync("first", Batch(messages: [Message("only-first", GroupJid)]),
            OwnNumbers, At, CancellationToken.None);
        var comparison = new EfWhatsAppReaderComparison(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options));
        var report = await comparison.ReadAsync(At.AddSeconds(-1), At.AddMinutes(1),
            ["first", "second", "third"], CancellationToken.None);
        Assert.All(report.Readers, reader => Assert.Equal(1, reader.SharedMessages));
        Assert.Equal(1, report.Readers[0].OnlyReaderMessages);
        Assert.Equal(0, report.Readers[1].OnlyReaderMessages);
        Assert.Equal(0d, report.Readers[0].MeanFirstReceiptLagSeconds);
        Assert.Equal(2d, report.Readers[1].MeanFirstReceiptLagSeconds);
        Assert.Equal(5d, report.Readers[2].MeanFirstReceiptLagSeconds);
        var crossing = await comparison.ReadAsync(At.AddSeconds(1), At.AddMinutes(1),
            ["first", "second", "third"], CancellationToken.None);
        Assert.All(crossing.Readers, reader =>
        {
            Assert.Equal(0, reader.OnlyReaderMessages);
            Assert.Equal(0, reader.SharedMessages);
        });
    }

    [Fact]
    public async Task RepeatedMediaPutsCountBytesByReaderWithoutDuplicatingTheMessageReference()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("first", Batch(messages: [Message("shared-media", GroupJid)]), OwnNumbers, At, CancellationToken.None);
        var digest = new string('A', 64);
        var key = WhatsAppMediaKeys.KeyOf(digest);
        await Task.WhenAll(
            store.RecordStagedMediaAsync("first", "shared-media", key, digest, 10, At, CancellationToken.None),
            store.RecordStagedMediaAsync("second", "shared-media", key, digest, 10, At.AddSeconds(1), CancellationToken.None),
            store.RecordStagedMediaAsync("third", "shared-media", key, digest, 10, At.AddSeconds(2), CancellationToken.None));
        await store.RecordStagedMediaAsync("first", "shared-media", key, digest, 10, At.AddSeconds(3), CancellationToken.None);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE StagedBlobKey IS NOT NULL"));
        Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMediaReaderObservations"));
        Assert.Equal(40L, await database.ScalarAsync<long>("SELECT SUM(PutBytes) FROM WhatsAppMediaReaderObservations"));
        Assert.Equal(4L, await database.ScalarAsync<long>("SELECT SUM(PutCount) FROM WhatsAppMediaReaderObservations"));
        var comparison = new EfWhatsAppReaderComparison(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options));
        var report = await comparison.ReadAsync(At.AddSeconds(-1), At.AddMinutes(1),
            ["first", "second", "third"], CancellationToken.None);
        Assert.All(report.Readers, reader => Assert.Equal(1, reader.SharedMedia));
        Assert.Equal(20, report.Readers[0].RetainedMediaPutBytes);
        Assert.Equal(1d, report.Readers[1].MeanMediaFirstReceiptLagSeconds);
        var crossing = await comparison.ReadAsync(At.AddMilliseconds(500), At.AddMinutes(1),
            ["first", "second", "third"], CancellationToken.None);
        Assert.All(crossing.Readers, reader =>
        {
            Assert.Equal(0, reader.OnlyReaderMedia);
            Assert.Equal(0, reader.SharedMedia);
        });
    }

    [Fact]
    public async Task ThreeReadersUploadingTheSameImageKeepOneStagedFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        byte[] image = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var digest = SHA256.HashData(image);
        var fileHash = Convert.ToBase64String(digest);
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            await store.ApplyBatchAsync("first", Batch(messages: [Message("image-reader", GroupJid,
                type: "image", fileHash: fileHash)]), OwnNumbers, At, CancellationToken.None);
            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");
            var stage = new StageWhatsAppMedia(store, new FileSystemWhatsAppMediaStaging(root), TimeProvider.System);
            var results = await Task.WhenAll(
                stage.ExecuteAsync("first", "image-reader", "image/jpeg", fileHash, null, image, CancellationToken.None),
                stage.ExecuteAsync("second", "image-reader", "image/jpeg", fileHash, null, image, CancellationToken.None),
                stage.ExecuteAsync("third", "image-reader", "image/jpeg", fileHash, null, image, CancellationToken.None));
            Assert.All(results, result => Assert.Equal(WhatsAppMediaOutcome.Stored, result.Outcome));
            Assert.Single(Directory.GetFiles(Path.Combine(root, "whatsapp-staging")));
            Assert.Equal(3, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMediaReaderObservations"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task NewMessagesAdvanceEachReadersActivityButReplaysDoNot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);
        var states = new EfWhatsAppBridgeStateStore(factory);
        var message = Batch(messages: [Message("new-activity", GroupJid, body: "new")]);
        await store.ApplyBatchAsync("first", message, OwnNumbers, At, CancellationToken.None);
        await store.ApplyBatchAsync("second", message, OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        Assert.Equal(At, (await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
        Assert.Equal(At.AddMinutes(1), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        await store.ApplyBatchAsync("second", message with { BatchId = Guid.NewGuid() }, OwnNumbers, At.AddMinutes(2), CancellationToken.None);
        Assert.Equal(At.AddMinutes(1), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        var another = Batch(messages: [Message("another-activity", GroupJid, body: "another")]);
        await store.ApplyBatchAsync("second", another, OwnNumbers, At.AddMinutes(3), CancellationToken.None);
        Assert.Equal(At.AddMinutes(3), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        Assert.Equal(At, (await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
    }

    [Fact]
    public async Task AReaderDetectsItsOwnEditAndReceiptAfterAnotherReaderAndIgnoresAReplay()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);
        var states = new EfWhatsAppBridgeStateStore(factory);
        var initial = Batch(messages: [Message("reader-change", GroupJid, body: "before")]);
        await store.ApplyBatchAsync("first", initial, OwnNumbers, At, CancellationToken.None);
        await store.ApplyBatchAsync("second", initial, OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        var edit = Batch(messages: [Message("reader-change", GroupJid, body: "after", editedAt: At.AddMinutes(2))]);
        await store.ApplyBatchAsync("first", edit, OwnNumbers, At.AddMinutes(3), CancellationToken.None);
        await store.ApplyBatchAsync("second", edit, OwnNumbers, At.AddMinutes(4), CancellationToken.None);
        Assert.Equal(At.AddMinutes(4), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        await store.ApplyBatchAsync("second", edit with { SentAtUtc = At.AddMinutes(5) }, OwnNumbers, At.AddMinutes(5), CancellationToken.None);
        var oldBootstrap = initial with { IsBootstrapChunk = true, BatchId = Guid.NewGuid(), SentAtUtc = At.AddMinutes(6) };
        await store.ApplyBatchAsync("second", oldBootstrap, OwnNumbers, At.AddMinutes(6), CancellationToken.None);
        await store.ApplyBatchAsync("second", edit, OwnNumbers, At.AddMinutes(6).AddSeconds(30), CancellationToken.None);
        Assert.Equal(At.AddMinutes(4), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        var receipt = Batch(receipts: [new("reader-change", MemberOne, null, At.AddMinutes(6), null, null)]);
        await store.ApplyBatchAsync("first", receipt, OwnNumbers, At.AddMinutes(7), CancellationToken.None);
        await store.ApplyBatchAsync("second", receipt, OwnNumbers, At.AddMinutes(8), CancellationToken.None);
        Assert.Equal(At.AddMinutes(8), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
        await store.ApplyBatchAsync("second", receipt, OwnNumbers, At.AddMinutes(9), CancellationToken.None);
        await store.ApplyBatchAsync("second", Batch(receipts: [new("reader-change", MemberOne, null, null, null, null)]),
            OwnNumbers, At.AddMinutes(10), CancellationToken.None);
        Assert.Equal(At.AddMinutes(8), (await states.GetAsync("second", CancellationToken.None))!.LastStoreChangeUtc);
    }

    [Fact]
    public async Task ConcurrentChangesKeepTheNewestReaderActivityTime()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);
        var states = new EfWhatsAppBridgeStateStore(factory);
        await states.RecordAsync("first",
            new WhatsAppBridgeHealthReport("PC", true, 1, 1, 0, 0, 0, null, false, null, null),
            batchAccepted: false, At, CancellationToken.None);
        await Task.WhenAll(
            store.ApplyBatchAsync("first", Batch(messages: [Message("concurrent-a", GroupJid)]), OwnNumbers, At.AddMinutes(1), CancellationToken.None),
            store.ApplyBatchAsync("first", Batch(messages: [Message("concurrent-b", GroupJid)]), OwnNumbers, At.AddMinutes(2), CancellationToken.None));
        Assert.Equal(At.AddMinutes(2), (await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
    }

    [Fact]
    public async Task BootstrapAndRestartEstablishTheSameBaselineWithoutInventingMovement()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options);
        var states = new EfWhatsAppBridgeStateStore(factory);
        await states.RecordAsync("first",
            new WhatsAppBridgeHealthReport("PC", true, 1, 1, 0, 0, 0, null, false, null, null),
            batchAccepted: false, At, CancellationToken.None);
        var first = Message("bootstrap", GroupJid) with { FreshRegistrations = ["AB12CDE", "XY98ZYX"] };
        var bootstrap = Batch(messages: [first], receipts: [new("bootstrap", MemberOne, null, At, null, null)])
            with { IsBootstrapChunk = true };
        await store.ApplyBatchAsync("first", bootstrap, OwnNumbers, At, CancellationToken.None);
        Assert.Null((await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
        await store.ApplyBatchAsync("first", Batch(messages: [Message("bootstrap", GroupJid, body: null)]),
            OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        Assert.Null((await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
        // A reader observation written before evidence existed is an unknown baseline.
        await database.ExecuteAsync("UPDATE WhatsAppMessageReaderObservations SET PayloadJson = NULL");
        await store.ApplyBatchAsync("first", Batch(messages: [first]), OwnNumbers, At.AddMinutes(2), CancellationToken.None);
        Assert.Null((await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
        var reversed = first with { FreshRegistrations = ["XY98ZYX", "AB12CDE"] };
        var restart = Batch(messages: [reversed], receipts: [new("bootstrap", MemberOne, "Name", At, null, null)])
            with { IsBootstrapChunk = true, SentAtUtc = At.AddMinutes(5) };
        await store.ApplyBatchAsync("first", restart, OwnNumbers, At.AddMinutes(5), CancellationToken.None);
        Assert.Null((await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
        var edited = Batch(messages: [Message("bootstrap", GroupJid, body: "new", editedAt: At.AddMinutes(6))])
            with { IsBootstrapChunk = true };
        await store.ApplyBatchAsync("first", edited, OwnNumbers, At.AddMinutes(7), CancellationToken.None);
        Assert.Equal(At.AddMinutes(7), (await states.GetAsync("first", CancellationToken.None))!.LastStoreChangeUtc);
    }

    [Fact]
    public async Task APictureAPlaceAPollAnEventAndAReceiversNameAreKeptAndAReplayOrALaterBatchWithoutThemClearsNone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        var picture = Message("m-picture", GroupJid, type: "image") with { InlineThumbnailBase64 = Convert.ToBase64String(jpeg) };
        var batch = Batch(
            messages:
            [
                picture,
                Message("m-bad", GroupJid, type: "image") with { InlineThumbnailBase64 = "not base64!" },
                Message("m-place", GroupJid, type: "location") with { LocationText = "Unit 4, Example Road", Latitude = 51.5, Longitude = -0.12 },
                Message("m-poll", GroupJid, type: "poll_creation") with { PollName = "Which day?" },
                Message("m-event", GroupJid, type: "event_creation") with { EventName = new string('e', 301) }
            ],
            receipts: [new("m-picture", MemberOne, "Member", At, null, null)]);

        Assert.Equal(new WhatsAppApplyResult(5, 0), await store.ApplyBatchAsync("default", batch, OwnNumbers, At, CancellationToken.None));
        Assert.Equal(
            new WhatsAppApplyResult(0, 0),
            await store.ApplyBatchAsync("default", batch, OwnNumbers, At.AddMinutes(1), CancellationToken.None));
        await store.ApplyBatchAsync("default",
            Batch(
                messages:
                [
                    picture with { InlineThumbnailBase64 = null },
                    Message("m-place", GroupJid, type: "location") with { Latitude = 91, Longitude = 0 },
                    Message("m-poll", GroupJid, type: "poll_creation"),
                    Message("m-event", GroupJid, type: "event_creation")
                ],
                receipts: [new("m-picture", MemberOne, null, At, At.AddMinutes(1), null)]),
            OwnNumbers, At.AddMinutes(2), CancellationToken.None);

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE Version <> 1"));
        Assert.Equal(jpeg, await database.ScalarAsync<byte[]>(
            "SELECT Thumbnail FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-picture'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-bad' AND Thumbnail IS NULL"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE LocationText = N'Unit 4, Example Road' AND Latitude = 51.5 AND Longitude = -0.12"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE PollName = N'Which day?'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'm-event' AND LEN(EventName) = 300"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM WhatsAppMessageReceipts WHERE ReceiverDisplayName = N'Member' AND ReadAtUtc IS NOT NULL"));
    }

    [Fact]
    public async Task ProviderIdsAndJidsAreComparedByteForByte()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);

        var applied = await store.ApplyBatchAsync("default",
            Batch(
                chats: [Chat("ABC@g.us", "Upper"), Chat("abc@g.us", "Lower")],
                messages: [Message("Msg-A", "ABC@g.us"), Message("msg-a", "abc@g.us")]),
            OwnNumbers,
            At,
            CancellationToken.None);

        Assert.Equal(new WhatsAppApplyResult(2, 0), applied);
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppChats"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task AnAckAnEditAReactionAndARevocationUpdateTheMessageAndARevocationIsNeverCleared()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("default",
            Batch(chats: [Chat(GroupJid, "Garage group", isGroup: true)], messages: [Message("m-1", GroupJid, ack: 1)]),
            OwnNumbers, At, CancellationToken.None);

        var edited = Message(
            "m-1", GroupJid, body: "Corrected text", ack: 3, editedAt: At.AddMinutes(2),
            reactions: [new WhatsAppReactionInput(MemberOne, "👍", At.AddMinutes(3))]);
        var updated = await store.ApplyBatchAsync("default", Batch(messages: [edited]), OwnNumbers, At.AddMinutes(4), CancellationToken.None);
        Assert.Equal(new WhatsAppApplyResult(0, 1), updated);
        await using (var reading = await database.CreateContextAsync())
        {
            var stored = await reading.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
            Assert.Equal("Corrected text", stored.Body);
            Assert.Equal(At.AddMinutes(2), stored.LatestEditTimestampUtc);
            using var reactionList = JsonDocument.Parse(stored.ReactionsJson!);
            var reaction = Assert.Single(reactionList.RootElement.EnumerateArray());
            Assert.Equal("👍", reaction.GetProperty("emoji").GetString());
        }

        var revoked = Message("m-1", GroupJid, body: null, ack: 3, editedAt: null, revokedAt: At.AddMinutes(5));
        await store.ApplyBatchAsync("default", Batch(messages: [revoked]), OwnNumbers, At.AddMinutes(6), CancellationToken.None);
        // A later batch that says nothing of the revocation or the edit does not undo either.
        await store.ApplyBatchAsync("default",
            Batch(messages: [Message("m-1", GroupJid, body: null, ack: 3)]), OwnNumbers, At.AddMinutes(7), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var message = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
        Assert.Equal(3, message.AckStatus);
        Assert.Null(message.Body);
        Assert.Equal(At.AddMinutes(2), message.LatestEditTimestampUtc);
        Assert.Equal(At.AddMinutes(5), message.RevokedAtUtc);
        Assert.True(message.Version > 1);
    }

    [Fact]
    public async Task OlderAndUnversionedSnapshotsDoNotUndoATimestampedEdit()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("default",
            Batch(messages:
            [
                Message("edit-order", GroupJid, body: "latest", editedAt: At.AddMinutes(3)) with { FreshRegistrations = ["AB12CDE"] },
                Message("edit-order", GroupJid, body: "older in batch", editedAt: At.AddMinutes(2)) with { FreshRegistrations = ["XY98ZYX"] }
            ]),
            OwnNumbers, At, CancellationToken.None);
        await store.ApplyBatchAsync("default",
            Batch(messages: [Message("edit-order", GroupJid, body: "older", editedAt: At.AddMinutes(2))]),
            OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        await store.ApplyBatchAsync("default",
            Batch(messages: [Message("edit-order", GroupJid, body: "unversioned") with { FreshRegistrations = ["XY98ZYX"] }]),
            OwnNumbers, At.AddMinutes(2), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var message = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("latest", message.Body);
        Assert.Equal("[\"AB12CDE\"]", message.FreshRegistrationsJson);
        Assert.Equal(At.AddMinutes(3), message.LatestEditTimestampUtc);
    }

    [Fact]
    public async Task EqualTimeSparseEditsReplaceSuppliedFieldsAndLeaveOmittedFieldsAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var editAt = At.AddMinutes(3);
        await store.ApplyBatchAsync("first-reader",
            Batch(messages:
            [
                Message("sparse-edit", GroupJid, body: "body-a", editedAt: editAt) with
                {
                    Caption = "caption-a",
                    FreshRegistrations = ["AB12CDE"]
                }
            ]), OwnNumbers, At, CancellationToken.None);

        var sameTime = Message("sparse-edit", GroupJid, body: "body-b", editedAt: editAt) with
        {
            Caption = null,
            FreshRegistrations = ["XY98ZYX"]
        };
        await store.ApplyBatchAsync("second-reader", Batch(messages: [sameTime]), OwnNumbers, At.AddMinutes(1), CancellationToken.None);
        await store.ApplyBatchAsync("second-reader", Batch(messages: [sameTime]), OwnNumbers, At.AddMinutes(2), CancellationToken.None);
        Assert.Equal("[\"XY98ZYX\"]", await database.ScalarAsync<string>(
            "SELECT FreshRegistrationsJson FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'sparse-edit'"));
        await store.ApplyBatchAsync("third-reader",
            Batch(messages:
            [
                Message("sparse-edit", GroupJid, body: null, editedAt: editAt) with
                {
                    Caption = "caption-b",
                    FreshRegistrations = []
                }
            ]), OwnNumbers, At.AddMinutes(3), CancellationToken.None);
        await store.ApplyBatchAsync("old-reader",
            Batch(messages:
            [
                Message("sparse-edit", GroupJid, body: "body-old", editedAt: editAt.AddMinutes(-1)) with
                {
                    Caption = "caption-old",
                    FreshRegistrations = ["CD34EFG"]
                }
            ]), OwnNumbers, At.AddMinutes(4), CancellationToken.None);
        await store.ApplyBatchAsync("unversioned-reader",
            Batch(messages:
            [
                Message("sparse-edit", GroupJid, body: "body-unversioned") with
                {
                    Caption = "caption-unversioned",
                    FreshRegistrations = ["EF56GHI"]
                }
            ]), OwnNumbers, At.AddMinutes(5), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var message = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("body-b", message.Body);
        Assert.Equal("caption-b", message.Caption);
        Assert.Null(message.FreshRegistrationsJson);
        Assert.Equal(editAt, message.LatestEditTimestampUtc);
        Assert.Null(message.RevokedAtUtc);
    }

    [Fact]
    public async Task ASparseReaderSnapshotKeepsKnownMediaAndSenderDetails()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var rich = Message("sparse", GroupJid, body: "known", type: "image", fileHash: "hash") with
        {
            MimeType = "image/jpeg", FileSize = 12, SenderDisplayName = "Sender", QuotedStanzaId = "quoted"
        };
        await store.ApplyBatchAsync("first", Batch(messages: [rich]), OwnNumbers, At, CancellationToken.None);
        await store.ApplyBatchAsync("second", Batch(messages: [Message("sparse", GroupJid, body: null, type: "image")]),
            OwnNumbers, At.AddSeconds(1), CancellationToken.None);
        await using var context = await database.CreateContextAsync();
        var kept = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("known", kept.Body);
        Assert.Equal("hash", kept.FileHash);
        Assert.Equal("image/jpeg", kept.MimeType);
        Assert.Equal(12, kept.FileSize);
        Assert.Equal("Sender", kept.SenderDisplayName);
        Assert.Equal("quoted", kept.QuotedStanzaId);
    }

    [Fact]
    public async Task AReplacedRosterDropsTheMembersItDoesNotListAndAnotherChatKeepsItsMembers()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("default",
            Batch(participants: [Roster(GroupJid, replace: true, MemberOne, MemberTwo), Roster(OtherChatJid, replace: true, MemberOne)]),
            OwnNumbers, At, CancellationToken.None);

        await store.ApplyBatchAsync("default",
            Batch(participants: [Roster(GroupJid, replace: true, MemberOne)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{GroupJid}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{OtherChatJid}'"));

        // A roster that does not replace only adds and updates.
        await store.ApplyBatchAsync("default",
            Batch(participants: [Roster(GroupJid, replace: false, MemberTwo)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM WhatsAppGroupParticipants p JOIN WhatsAppChats c ON c.Id = p.ChatId WHERE c.ChatJid = N'{GroupJid}'"));
    }

    [Fact]
    public async Task ACachedFileFlagReachesEveryMessageWithThatHashAndIsNotUnset()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("default",
            Batch(messages:
            [
                Message("img-1", GroupJid, type: "image", fileHash: "aGFzaC1vbmU="),
                Message("img-2", GroupJid, type: "image", fileHash: "aGFzaC1vbmU="),
                Message("img-3", GroupJid, type: "image", fileHash: "aGFzaC10d28=")
            ]),
            OwnNumbers, At, CancellationToken.None);

        await store.ApplyBatchAsync("default",
            Batch(mediaCached: [new("aGFzaC1vbmU=", At, 1024)]), OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsMediaLocallyCachedOnHost = 1"));

        // The same messages sent again without the flag stay marked.
        await store.ApplyBatchAsync("default",
            Batch(messages: [Message("img-1", GroupJid, type: "image", fileHash: "aGFzaC1vbmU=")]),
            OwnNumbers, At, CancellationToken.None);
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IsMediaLocallyCachedOnHost = 1"));
    }

    [Fact]
    public async Task OnlyChatsWithAConfirmedLinkOrAnOverrideAreWantedAndNoFileIsAskedForWithoutACaseLink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        await store.ApplyBatchAsync("default",
            Batch(
                chats: [Chat(GroupJid, "Confirmed"), Chat(OtherChatJid, "Suggested only"), Chat("111@g.us", "Override on"), Chat("222@g.us", "Override off")],
                messages: [Message("img-1", GroupJid, type: "image", fileHash: "aGFzaA==", cached: true)]),
            OwnNumbers, At, CancellationToken.None);
        await LinkAsync(database, GroupJid, "Confirmed");
        await LinkAsync(database, OtherChatJid, "Suggested");
        await LinkAsync(database, "222@g.us", "Confirmed");
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1 WHERE ChatJid = N'111@g.us'");
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0 WHERE ChatJid = N'222@g.us'");

        var instructions = await store.GetInstructionsAsync("reader", CancellationToken.None);
        Assert.Equal(14, instructions.RetentionDays);
        var wanted = instructions.MediaEligibleChatJids.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(2, wanted.Count);
        Assert.Equal("111@g.us", wanted[0]);
        Assert.Equal(GroupJid, wanted[1]);
        Assert.Empty(instructions.RequestedMedia);

        var key = WhatsAppMediaKeys.KeyOf(new string('C', 64));
        Assert.True(await store.RecordStagedMediaAsync("default", "img-1", key, new string('C', 64), 1, At, CancellationToken.None));
        Assert.Empty((await store.GetInstructionsAsync("reader", CancellationToken.None)).RequestedMedia);
        Assert.False(await store.RecordStagedMediaAsync("default", "nope", key, new string('C', 64), 1, At, CancellationToken.None));

        // With the setting off, a confirmed link alone no longer makes a chat wanted; an override still does.
        await database.ExecuteAsync("UPDATE WorkflowConfigurations SET WhatsAppAutoIngestLinkedChatImages = 0");
        var off = await store.GetInstructionsAsync("reader", CancellationToken.None);
        Assert.Equal("111@g.us", Assert.Single(off.MediaEligibleChatJids));
        var target = await store.FindMediaTargetAsync("img-1", CancellationToken.None);
        Assert.NotNull(target);
        Assert.False(target.ChatWantsMedia);
        Assert.Equal("aGFzaA==", target.FileHash);
        Assert.Null(await store.FindMediaTargetAsync("nope", CancellationToken.None));
    }

    [Fact]
    public async Task ThePurgeDeletesOnlyOldMessagesNoCaseLinkAndNoIntakeItemNamesOldestFirstInBatches()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var cutoff = At.AddDays(-14);
        var sharedKey = WhatsAppMediaKeys.KeyOf(new string('A', 64));
        var lonelyKey = WhatsAppMediaKeys.KeyOf(new string('B', 64));
        await store.ApplyBatchAsync("default",
            Batch(
                chats: [Chat(GroupJid, "Garage group", isGroup: true)],
                messages:
                [
                    Message("old-shared", GroupJid, at: At.AddDays(-20)),
                    Message("old-lonely", GroupJid, at: At.AddDays(-19)),
                    Message("old-linked", GroupJid, at: At.AddDays(-30)),
                    Message("old-intake", GroupJid, at: At.AddDays(-30)),
                    Message("new-shared", GroupJid, at: At.AddDays(-1)),
                    Message("edge", GroupJid, at: cutoff)
                ],
                receipts: [new("old-lonely", MemberOne, null, At.AddDays(-19), null, null)]),
            OwnNumbers, At, CancellationToken.None);
        await database.ExecuteAsync(
            $"""
            UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{sharedKey}' WHERE ProviderMessageId IN (N'old-shared', N'new-shared');
            UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{lonelyKey}' WHERE ProviderMessageId = N'old-lonely';
            """);
        var (caseId, receiptId) = await SeedCaseAsync(database);
        await using (var context = await database.CreateContextAsync())
        {
            var linked = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.ProviderMessageId == "old-linked");
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = linked.Id, CaseId = caseId, LinkedByActor = "test", LinkedAtUtc = At,
                LinkReason = "test", OperationKey = "purge-test"
            });
            var intake = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.ProviderMessageId == "old-intake");
            intake.IntakeReceiptId = receiptId;
            await context.SaveChangesAsync();
        }

        // One at a time, the oldest unlinked first. Its file is still named by a newer message.
        var first = await store.PurgeExpiredAsync(cutoff, 1, CancellationToken.None);
        Assert.Equal(1, first.DeletedMessages);
        Assert.Empty(first.UnreferencedMediaKeys);
        Assert.Equal(0, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'old-shared'"));

        var second = await store.PurgeExpiredAsync(cutoff, 500, CancellationToken.None);
        Assert.Equal(1, second.DeletedMessages);
        Assert.Equal(lonelyKey, Assert.Single(second.UnreferencedMediaKeys));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageReceipts"));

        var third = await store.PurgeExpiredAsync(cutoff, 500, CancellationToken.None);
        Assert.Equal(0, third.DeletedMessages);

        // Kept: the one linked to a Case, the one an intake item names, the new one and the one exactly at the cutoff.
        Assert.Equal(
            "edge,new-shared,old-intake,old-linked",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task ACanceledSessionLockWaitDoesNotClearTheConnectionPool()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var connectionString = new SqlConnectionStringBuilder(database.ConnectionString)
        {
            ApplicationName = "lock-test-" + Guid.NewGuid().ToString("N")
        }.ConnectionString;
        var factory = new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(connectionString).Options);
        int originalSession;
        await using (var pooled = new SqlConnection(connectionString))
        {
            await pooled.OpenAsync();
            await using var command = pooled.CreateCommand();
            command.CommandText = "SELECT @@SPID";
            originalSession = Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }
        await using var held = await SqlSessionAppLock.AcquireAsync(factory, "test-lock", "test lock", CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var same = await SqlSessionAppLock.AcquireAsync(factory, "test-lock", "test lock", timeout.Token);
        });
        Assert.NotNull(failure);
        Assert.True(timeout.IsCancellationRequested);
        await using var reopened = new SqlConnection(connectionString);
        await reopened.OpenAsync();
        await using var check = reopened.CreateCommand();
        check.CommandText = "SELECT @@SPID";
        Assert.Equal(originalSession, Convert.ToInt32(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task MediaLeasesSerializeTheSameHashAcrossStoreInstances()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var first = StoreOf(database);
        var second = StoreOf(database);
        var key = WhatsAppMediaKeys.KeyOf(new string('A', 64));
        var otherKey = WhatsAppMediaKeys.KeyOf(new string('B', 64));
        await using (await first.AcquireMediaLeaseAsync(key, CancellationToken.None))
        {
            await using var independent = await second.AcquireMediaLeaseAsync(otherKey, CancellationToken.None);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var same = await second.AcquireMediaLeaseAsync(key, timeout.Token);
            });
            Assert.NotNull(failure);
            Assert.True(timeout.IsCancellationRequested);
        }
        await using var released = await second.AcquireMediaLeaseAsync(key, CancellationToken.None);
    }

    [Fact]
    public async Task ANewReferenceAfterPurgeSelectionKeepsTheStagedBytes()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var content = "shared file"u8.ToArray();
        var digest = SHA256.HashData(content);
        var hex = Convert.ToHexString(digest);
        var hash = Convert.ToBase64String(digest);
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var key = await staging.StoreAsync(hex, content, "image/jpeg", CancellationToken.None);
            await store.ApplyBatchAsync("first", Batch(messages:
            [
                Message("old-purge", GroupJid, at: At.AddDays(-20), type: "image", fileHash: hash),
                Message("new-upload", GroupJid, at: At, type: "image", fileHash: hash)
            ]), OwnNumbers, At, CancellationToken.None);
            await database.ExecuteAsync($"UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'{key}' WHERE ProviderMessageId = N'old-purge'");
            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");
            var paused = new PausingPurgeStore(store);
            var purge = new PurgeExpiredWhatsAppData(paused, staging, new FixedTimeProvider(At));
            var running = purge.ExecuteAsync(CancellationToken.None);
            try
            {
                await paused.Selected.Task.WaitAsync(TimeSpan.FromSeconds(15));
                var stage = new StageWhatsAppMedia(store, staging, new FixedTimeProvider(At));
                var result = await stage.ExecuteAsync("second", "new-upload", "image/jpeg", hash, hex, content, CancellationToken.None);
                Assert.Equal(WhatsAppMediaOutcome.Stored, result.Outcome);
            }
            finally
            {
                paused.Resume.TrySetResult();
            }
            var summary = await running;
            Assert.Equal(1, summary.DeletedMessages);
            Assert.Equal(0, summary.DeletedFiles);
            Assert.Equal(content, (await staging.ReadAsync(key, CancellationToken.None))!.Value.ToArray());
            Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'new-upload' AND StagedBlobKey IS NOT NULL"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PublicationAfterPurgeSelectionKeepsTheMessageRow()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var digest = new string('B', 64);
        var key = WhatsAppMediaKeys.KeyOf(digest);
        await StoreOf(database).ApplyBatchAsync(
            "reader",
            Batch(messages: [Message("publish-after-select", GroupJid, at: At.AddDays(-20))]),
            OwnNumbers,
            At,
            CancellationToken.None);
        var interceptor = new BeforePurgeDeleteInterceptor();
        var purgeStore = StoreOf(database, interceptor);
        var purge = purgeStore.PurgeExpiredAsync(At.AddDays(-10), 10, CancellationToken.None);

        await interceptor.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var writer = StoreOf(database);
        Assert.True(await writer.RecordStagedMediaAsync(
            "reader", "publish-after-select", key, digest, 4, At, CancellationToken.None));
        interceptor.Resume.TrySetResult();

        var result = await purge;
        Assert.Equal(0, result.DeletedMessages);
        Assert.Empty(result.UnreferencedMediaKeys);
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'publish-after-select' AND StagedBlobKey IS NOT NULL"));
    }

    [Fact]
    public async Task ReceiptTokenPreservedAfterPurgeSelectionKeepsSkippedMember()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var writer = StoreOf(database);
        var bursts = BurstStoreOf(database);
        var timestamp = At.AddDays(-20);
        var digest = new string('F', 64);
        var key = WhatsAppMediaKeys.KeyOf(digest);
        var fileHash = Convert.ToBase64String(Convert.FromHexString(digest));
        await writer.ApplyBatchAsync(
            "reader",
            Batch(messages: [Message("skip-after-select", GroupJid, at: timestamp, type: "image", fileHash: fileHash)
                with { MimeType = "image/jpeg" }]),
            OwnNumbers,
            At,
            CancellationToken.None);
        Assert.True(await writer.RecordStagedMediaAsync(
            "reader", "skip-after-select", key, digest, 1, At, CancellationToken.None));
        var messageId = await database.ScalarAsync<Guid>(
            "SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'skip-after-select'");
        var chatId = await database.ScalarAsync<Guid>("SELECT Id FROM WhatsAppChats WHERE ChatJid = N'" + GroupJid + "'");
        var memberToken = WhatsAppBurstIntake.MemberToken(messageId, 0);
        var claim = new WhatsAppBurstClaim(messageId, chatId, WhatsAppBurstIntake.GroupToken(messageId),
            null, timestamp, [new(messageId, 0, memberToken, timestamp, key, "image/jpeg", "image.jpg")]);

        var interceptor = new BeforePurgeDeleteInterceptor();
        var purge = StoreOf(database, interceptor).PurgeExpiredAsync(At.AddDays(-10), 10, CancellationToken.None);
        try
        {
            await interceptor.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(await bursts.ClaimAsync(claim, At, CancellationToken.None));
            await using (var context = await database.CreateContextAsync())
            {
                var receiptId = Guid.NewGuid();
                context.IntakeReceipts.Add(new IntakeReceiptEntity
                {
                    Id = receiptId,
                    SourceFileName = "receipt.jpg",
                    MediaType = "image/jpeg",
                    SourceLength = 1,
                    SourceHash = receiptId.ToString("N") + receiptId.ToString("N"),
                    SourceChannel = "whatsapp",
                    ExternalReceiptToken = memberToken,
                    ReceivedAtUtc = At,
                    ProcessedAtUtc = At,
                    SourceReaderKey = "reader",
                    SourceReaderVersion = "1",
                    Version = 1,
                    Decision = "needs_sorting",
                    DecisionReason = "test fixture",
                    EvidenceJson = EfIntakeReceiptStore.SerializeEvidence([]),
                    FieldsJson = EfIntakeReceiptStore.SerializeFields([]),
                    OcrCandidatesJson = EfIntakeReceiptStore.SerializeEnvelope<IReadOnlyList<ScannedPdfOcrCandidate>>([])
                });
                await context.SaveChangesAsync();
            }
            await bursts.AbandonClaimAsSkippedAsync(messageId, At,
                Assert.Single(await bursts.ListPendingClaimsAsync(100, null, CancellationToken.None), claim => claim.FirstMessageId == messageId), CancellationToken.None);
            Assert.Equal(memberToken, await database.ScalarAsync<string>(
                "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE Id = '" + messageId.ToString("D") + "'"));
        }
        finally
        {
            interceptor.Resume.TrySetResult();
        }

        var result = await purge;
        Assert.Equal(0, result.DeletedMessages);
        Assert.Empty(result.UnreferencedMediaKeys);
        Assert.Equal(memberToken, await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE Id = '" + messageId.ToString("D") + "'"));
    }

    [Fact]
    public async Task LosingMediaPutDeletesItsUnreferencedObject()
    {
        var content = new byte[] { 1, 2, 3, 4 };
        var digest = SHA256.HashData(content);
        var hex = Convert.ToHexString(digest);
        var hash = Convert.ToBase64String(digest);
        await AssertLosingMediaPutAsync(content, hex, hash, keepMessageReference: false, keepClaimReference: false);
    }

    [Fact]
    public async Task LosingMediaPutKeepsObjectReferencedByAnotherMessage()
    {
        var content = new byte[] { 5, 6, 7, 8 };
        var digest = SHA256.HashData(content);
        var hex = Convert.ToHexString(digest);
        var hash = Convert.ToBase64String(digest);
        await AssertLosingMediaPutAsync(content, hex, hash, keepMessageReference: true, keepClaimReference: false);
    }

    [Fact]
    public async Task LosingMediaPutKeepsObjectReferencedOnlyByPendingClaim()
    {
        var content = new byte[] { 9, 10, 11, 12 };
        var digest = SHA256.HashData(content);
        var hex = Convert.ToHexString(digest);
        var hash = Convert.ToBase64String(digest);
        await AssertLosingMediaPutAsync(content, hex, hash, keepMessageReference: false, keepClaimReference: true);
    }

    private static async Task AssertLosingMediaPutAsync(
        byte[] content,
        string hex,
        string hash,
        bool keepMessageReference,
        bool keepClaimReference)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        var retained = new List<WhatsAppMessageInput>
        {
            Message("losing-target", GroupJid, at: At, type: "image", fileHash: hash)
        };
        if (keepMessageReference || keepClaimReference)
        {
            retained.Add(Message("retained-reference", GroupJid, at: At, type: "image", fileHash: hash));
        }
        await store.ApplyBatchAsync("reader", Batch(messages: retained), OwnNumbers, At, CancellationToken.None);
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");

        var key = WhatsAppMediaKeys.KeyOf(hex);
        if (keepMessageReference)
        {
            Assert.True(await store.RecordStagedMediaAsync("reader", "retained-reference", key, hex, content.Length, At, CancellationToken.None));
        }
        if (keepClaimReference)
        {
            var retainedId = await database.ScalarAsync<Guid>(
                "SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'retained-reference'");
            var chatId = await database.ScalarAsync<Guid>("SELECT Id FROM WhatsAppChats WHERE ChatJid = N'" + GroupJid + "'");
            var submissionToken = WhatsAppBurstIntake.GroupToken(retainedId);
            var memberToken = WhatsAppBurstIntake.MemberToken(retainedId, 0);
            await using var context = await database.CreateContextAsync();
            context.Add(new WhatsAppBurstClaimEntity
            {
                FirstMessageId = retainedId,
                ChatId = chatId,
                SubmissionToken = submissionToken,
                State = WhatsAppBurstClaimStates.Pending,
                ClaimedAtUtc = At,
                FirstTimestampUtc = At
            });
            context.Add(new WhatsAppBurstClaimMemberEntity
            {
                MessageId = retainedId,
                FirstMessageId = retainedId,
                Ordinal = 0,
                MemberToken = memberToken,
                TimestampUtc = At,
                StagedBlobKey = key,
                MimeType = "image/jpeg",
                FileName = "image.jpg"
            });
            await context.SaveChangesAsync();
        }

        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var losingStore = new PausingPurgeStore(store, async () =>
                await database.ExecuteAsync("DELETE FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'losing-target'"));
            var stage = new StageWhatsAppMedia(losingStore, staging, new FixedTimeProvider(At));
            var result = await stage.ExecuteAsync("reader", "losing-target", "image/jpeg", hash, hex, content, CancellationToken.None);

            Assert.Equal(WhatsAppMediaOutcome.UnknownMessage, result.Outcome);
            var stored = await staging.ReadAsync(key, CancellationToken.None);
            Assert.Equal(keepMessageReference || keepClaimReference, stored is not null);
            if (stored is not null)
            {
                Assert.Equal(content, stored.Value.ToArray());
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TheRetentionDaysAreTheStoredSetting()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = StoreOf(database);
        Assert.Equal(14, await store.GetRetentionDaysAsync(CancellationToken.None));

        await database.ExecuteAsync("UPDATE WorkflowConfigurations SET WhatsAppRetentionDays = 3");
        Assert.Equal(3, await store.GetRetentionDaysAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StagedFilesAreKeptOnceByContentReadBackAndDeletedWithoutError()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var hash = Convert.ToHexString(SHA256.HashData("first"u8));
            var key = await staging.StoreAsync(hash, "first"u8.ToArray(), "image/png", CancellationToken.None);
            Assert.Equal("whatsapp-staging/" + hash, key);
            // Content is named by its hash, so a second write of the name leaves the first.
            Assert.Equal(key, await staging.StoreAsync(hash, "first"u8.ToArray(), "image/png", CancellationToken.None));
            Assert.Equal("first"u8.ToArray(), (await staging.ReadAsync(key, CancellationToken.None))!.Value.ToArray());

            await staging.DeleteAsync(key, CancellationToken.None);
            Assert.Null(await staging.ReadAsync(key, CancellationToken.None));
            await staging.DeleteAsync(key, CancellationToken.None);

            await Assert.ThrowsAsync<ArgumentException>(
                () => staging.ReadAsync("whatsapp-staging/../outside", CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                () => staging.StoreAsync("not-a-hash", "x"u8.ToArray(), "image/png", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CancelledPublicationLeavesNoPartialHashFileAndRetryPublishesCompleteContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var content = "complete file"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(content));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                staging.StoreAsync(hash, content, "image/jpeg", new CancellationToken(canceled: true)));
            Assert.Empty(Directory.GetFiles(Path.Combine(root, "whatsapp-staging")));
            var key = await staging.StoreAsync(hash, content, "image/jpeg", CancellationToken.None);
            Assert.Equal(content, (await staging.ReadAsync(key, CancellationToken.None))!.Value.ToArray());
            Assert.Single(Directory.GetFiles(Path.Combine(root, "whatsapp-staging")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AnExistingPartialHashFileIsReplacedOnlyByVerifiedContent()
    {
        var root = Path.Combine(Path.GetTempPath(), "Pegasus.IntegrationTests", Guid.NewGuid().ToString("N"));
        try
        {
            var staging = new FileSystemWhatsAppMediaStaging(root);
            var content = "complete file"u8.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(content));
            var directory = Path.Combine(root, "whatsapp-staging");
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, hash), "partial"u8.ToArray());
            await Assert.ThrowsAsync<IOException>(() => staging.StoreAsync(hash, "wrong"u8.ToArray(), "image/jpeg", CancellationToken.None));
            Assert.Equal("partial"u8.ToArray(), await File.ReadAllBytesAsync(Path.Combine(directory, hash)));
            var key = await staging.StoreAsync(hash, content, "image/jpeg", CancellationToken.None);
            Assert.Equal(WhatsAppMediaKeys.KeyOf(hash), key);
            Assert.Single(Directory.GetFiles(directory));
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(directory, hash)));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class PausingPurgeStore(IWhatsAppStore inner, Func<Task>? beforeRecord = null) : IWhatsAppStore
    {
        public TaskCompletionSource Selected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<WhatsAppApplyResult> ApplyBatchAsync(string readerId, WhatsAppIngestBatch batch, WhatsAppOwnNumbers ownNumbers,
            DateTimeOffset nowUtc, CancellationToken cancellationToken) => inner.ApplyBatchAsync(readerId, batch, ownNumbers, nowUtc, cancellationToken);
        public Task<WhatsAppBridgeInstructions> GetInstructionsAsync(string readerId, CancellationToken cancellationToken) => inner.GetInstructionsAsync(readerId, cancellationToken);
        public Task<WhatsAppMediaTarget?> FindMediaTargetAsync(string providerMessageId, CancellationToken cancellationToken) => inner.FindMediaTargetAsync(providerMessageId, cancellationToken);
        public async Task<bool> RecordStagedMediaAsync(string readerId, string providerMessageId, string storageKey, string sha256,
            long byteCount, DateTimeOffset nowUtc, CancellationToken cancellationToken, string? frozenStagedBlobKey = null,
            bool validateTargetAtPublication = false)
        {
            if (beforeRecord is not null)
            {
                await beforeRecord();
            }
            return await inner.RecordStagedMediaAsync(readerId, providerMessageId, storageKey, sha256, byteCount, nowUtc,
                cancellationToken, frozenStagedBlobKey, validateTargetAtPublication);
        }
        public Task<IAsyncDisposable> AcquireMediaLeaseAsync(string storageKey, CancellationToken cancellationToken) => inner.AcquireMediaLeaseAsync(storageKey, cancellationToken);
        public Task<bool> IsMediaReferencedAsync(string storageKey, CancellationToken cancellationToken) => inner.IsMediaReferencedAsync(storageKey, cancellationToken);
        public Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken) => inner.GetRetentionDaysAsync(cancellationToken);
        public async Task<WhatsAppPurgeResult> PurgeExpiredAsync(DateTimeOffset cutoffUtc, int maximumMessages, CancellationToken cancellationToken)
        {
            var result = await inner.PurgeExpiredAsync(cutoffUtc, maximumMessages, cancellationToken);
            Selected.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private static EfWhatsAppStore StoreOf(LocalDbTestDatabase database, BeforePurgeDeleteInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString);
        if (interceptor is not null)
        {
            options.AddInterceptors(interceptor);
        }

        return new(new PooledDbContextFactory<PegasusDbContext>(options.Options));
    }

    private static EfWhatsAppBurstStore BurstStoreOf(LocalDbTestDatabase database) =>
        new(new PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString).Options));

    private sealed class BeforePurgeDeleteInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("DELETE", StringComparison.Ordinal)
                && command.CommandText.Contains("RetainedWhatsAppMessages", StringComparison.Ordinal)
                && !Reached.Task.IsCompleted)
            {
                Reached.TrySetResult();
                await Resume.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private static WhatsAppIngestBatch Batch(
        IReadOnlyList<WhatsAppIdentityInput>? identities = null,
        IReadOnlyList<WhatsAppChatInput>? chats = null,
        IReadOnlyList<WhatsAppRosterInput>? participants = null,
        IReadOnlyList<WhatsAppMessageInput>? messages = null,
        IReadOnlyList<WhatsAppReceiptInput>? receipts = null,
        IReadOnlyList<WhatsAppMediaCachedInput>? mediaCached = null) =>
        new(
            Guid.NewGuid(), false, At,
            new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
            identities, chats, participants, messages, receipts, mediaCached, null);

    private static WhatsAppChatInput Chat(string jid, string name, bool isGroup = false) =>
        new(jid, name, isGroup, null, null, null, null, null, false, At, 0, 0, null, false, false);

    private static WhatsAppRosterInput Roster(string groupJid, bool replace, params string[] members) =>
        new(groupJid, replace, [.. members.Select(jid => new WhatsAppParticipantInput(jid, jid, null, false, false))]);

    private static WhatsAppMessageInput Message(
        string id,
        string chatJid,
        bool fromMe = false,
        DateTimeOffset? at = null,
        string? body = "hello",
        string type = "chat",
        string? senderPhone = null,
        int? ack = null,
        string? fileHash = null,
        bool cached = false,
        DateTimeOffset? revokedAt = null,
        DateTimeOffset? editedAt = null,
        IReadOnlyList<WhatsAppReactionInput>? reactions = null) =>
        new(
            id, null, chatJid, fromMe, null, null, senderPhone, at ?? At, type, null, ack, false, body, null, null,
            null, null, fileHash, cached, null, null, null, null, null, null, reactions, editedAt, revokedAt);

    private static async Task LinkAsync(LocalDbTestDatabase database, string chatJid, string state)
    {
        await using var context = await database.CreateContextAsync();
        var chatId = await context.Set<WhatsAppChatEntity>().Where(chat => chat.ChatJid == chatJid).Select(chat => chat.Id).SingleAsync();
        var organizationId = Guid.NewGuid();
        context.Add(new OrganizationEntity { Role = "repairer", Id = organizationId, Name = "WhatsApp ingest " + chatJid, Version = 0 });
        context.Add(new WhatsAppChatContactLinkEntity
        {
            Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = organizationId, State = state,
            EvidenceKind = "test", CreatedAtUtc = At, OperationKey = "ingest-" + chatId.ToString("N")
        });
        await context.SaveChangesAsync();
    }

    private static async Task<(Guid CaseId, Guid ReceiptId)> SeedCaseAsync(LocalDbTestDatabase database)
    {
        await using var context = await database.CreateContextAsync();
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        const string reference = "WA-1";
        context.AddRange(
            new OrganizationEntity { Role = "principal", Id = organizationId, Name = "WhatsApp purge test", Version = 0 },
            new PrincipalSequenceLineageEntity { Id = lineageId, CreatedAtUtc = At },
            new PrincipalEntity
            {
                Id = principalId, OrganizationId = organizationId, SequenceLineageId = lineageId,
                Code = reference, IsActive = true, Version = 0
            },
            new IntakeReceiptEntity
            {
                Id = receiptId,
                SourceFileName = "whatsapp-purge.pdf",
                MediaType = "application/pdf",
                SourceLength = 1,
                SourceHash = new string('0', 64),
                SourceChannel = "manual_upload",
                ExternalReceiptToken = "whatsapp-purge:" + receiptId.ToString("N"),
                ReceivedAtUtc = At,
                ProcessedAtUtc = At,
                SourceReaderKey = "whatsapp-purge-test",
                SourceReaderVersion = "1",
                Version = 0,
                Decision = "case_created",
                DecisionReason = "WhatsApp purge test",
                EvidenceJson = "[]",
                FieldsJson = "[]",
                OcrCandidatesJson = "[]"
            },
            new CaseEntity
            {
                Id = caseId, PrincipalId = principalId, SequenceLineageId = lineageId, Year = 2031, Sequence = 1,
                Reference = reference, Type = "inspection", InitialState = "NotReady", CustodyState = "confirmed",
                OriginIntakeReceiptId = receiptId, CreatedAtUtc = At, Version = 1, ConcurrencyToken = Guid.NewGuid()
            });
        await context.SaveChangesAsync();
        return (caseId, receiptId);
    }
}
