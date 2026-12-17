using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Which images of a chat whose files Pegasus wants are ready to be filed as
/// one burst, and what a settled message keeps, against a real database.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed partial class WhatsAppBurstPersistenceTests
{
    private const string ChatJid = "447700900300@s.whatsapp.net";
    private const string Author = "447700900300@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly byte[] ReceiptBytes = [1];
    private static readonly byte[] SyntheticProbeBytes = [0xFF, 0xD8, 0xFF];

    [Fact]
    public async Task OneSendersQuietImagesAreOneBurstAndAGapStartsTheNextOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("a-1", At),
            Image("a-2", At.AddSeconds(60)),
            Image("b-1", At.AddSeconds(300)),
            Image("c-1", At.AddSeconds(310)) with { AuthorJid = "447700900999@s.whatsapp.net" });
        await ReadyAsync(database, wanted: true);

        var bursts = await StoreOf(database).ListSettledAsync(At.AddMinutes(30), 10, CancellationToken.None);

        Assert.Equal(
            ["a-1,a-2", "b-1", "c-1"],
            await Task.WhenAll(bursts.Select(burst => NamesAsync(database, burst))));
        Assert.All(bursts.SelectMany(burst => burst.LinkedCaseIds.Values), cases => Assert.Empty(cases));
        Assert.All(bursts.SelectMany(burst => burst.Images), image => Assert.StartsWith("whatsapp-staging/", image.StagedBlobKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABurstWaitsFiveMinutesFromRetentionForAnUncachedFileAndAnHourFromMessageTimeForACachedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        const string otherAuthor = "447700900998@s.whatsapp.net";
        // Catch-up messages sent 3 hours earlier are retained at At + 3h, alongside a live cached burst.
        await ApplyAtAsync(
            database,
            At.AddHours(3),
            Image("catchup-ok", At),
            Image("catchup-missing", At.AddSeconds(60)),
            Image("cached-missing", At.AddHours(3)) with { AuthorJid = otherAuthor, IsMediaLocallyCached = true },
            Image("cached-ok", At.AddHours(3).AddSeconds(60)) with { AuthorJid = otherAuthor });
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = NULL WHERE ProviderMessageId IN (N'catchup-missing', N'cached-missing')");
        var store = StoreOf(database);

        // 4 minutes after retention: catchup-missing is 3 hours old by message time, but still gets its 5-minute retention wait,
        // and keeps that wait when the office PC caches it during those 5 minutes.
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3).AddMinutes(4), 10, CancellationToken.None));
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET IsMediaLocallyCachedOnHost = 1 WHERE ProviderMessageId = N'catchup-missing'");
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3).AddMinutes(4), 10, CancellationToken.None));

        // 20 minutes after retention: catchup-missing (>5m from retention and >1h from message time) is left out so catchup-ok settles;
        // cached-missing (<1h from message time) still waits.
        var afterUncachedWait = await store.ListSettledAsync(At.AddHours(3).AddMinutes(20), 10, CancellationToken.None);
        Assert.Equal(["catchup-ok"], await Task.WhenAll(afterUncachedWait.Select(burst => NamesAsync(database, burst))));

        // Past an hour from message time: cached-missing is left out too and cached-ok settles.
        var afterCachedWait = await store.ListSettledAsync(At.AddHours(4).AddMinutes(2), 10, CancellationToken.None);
        Assert.Equal(["catchup-ok", "cached-ok"], await Task.WhenAll(afterCachedWait.Select(burst => NamesAsync(database, burst))));

        // Once catchup-ok is marked submitted, a late-arriving file for catchup-missing settles as its own burst.
        var settledFirst = afterUncachedWait[0];
        await store.MarkSubmittedAsync([new(settledFirst.FirstMessageId, WhatsAppBurstIntake.GroupToken(settledFirst.FirstMessageId))], At.AddHours(4).AddMinutes(2), CancellationToken.None);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'c', 64) WHERE ProviderMessageId = N'catchup-missing'");
        var lateBurst = await store.ListSettledAsync(At.AddHours(4).AddMinutes(3), 10, CancellationToken.None);
        Assert.Equal(["catchup-missing", "cached-ok"], await Task.WhenAll(lateBurst.Select(burst => NamesAsync(database, burst))));
    }

    [Fact]
    public async Task OnlyReceivedJpegAndPngImagesOfAChatWhoseFilesAreWantedCount()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("ok", At),
            Image("sent", At.AddMinutes(5)) with { FromMe = true },
            Image("sticker", At.AddMinutes(10)) with { MessageType = "sticker" },
            Image("doc", At.AddMinutes(15)) with { MimeType = "application/pdf" },
            Image("revoked", At.AddMinutes(20)) with { RevokedAtUtc = At.AddMinutes(21) },
            Image("png", At.AddMinutes(25)) with { MimeType = "image/png" });
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'e', 64)");
        var store = StoreOf(database);

        var bursts = await store.ListSettledAsync(At.AddHours(3), 10, CancellationToken.None);

        Assert.Equal(["ok", "png"], (await Task.WhenAll(bursts.Select(burst => NamesAsync(database, burst)))));
        Assert.Equal("whatsapp-" + At.AddMinutes(25).UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture), bursts[1].Images[0].FileName[..24]);
        Assert.EndsWith(".png", bursts[1].Images[0].FileName, StringComparison.Ordinal);

        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
        Assert.Empty(await store.ListSettledAsync(At.AddHours(3), 10, CancellationToken.None));
    }

    [Fact]
    public async Task AMarkedMessageIsNotListedAgainAndItsReceiptIsKeptOnceThereIsOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("m-1", At), Image("m-2", At.AddSeconds(10)));
        await ReadyAsync(database, wanted: true);
        var store = StoreOf(database);
        var burst = Assert.Single(await store.ListSettledAsync(At.AddMinutes(30), 10, CancellationToken.None));
        var token = WhatsAppBurstIntake.GroupToken(burst.FirstMessageId);

        await store.MarkSubmittedAsync(
            [.. burst.Images.Select((image, ordinal) => new WhatsAppBurstMember(image.MessageId, WhatsAppBurstIntake.MemberToken(burst.FirstMessageId, ordinal)))],
            At.AddMinutes(30),
            CancellationToken.None);

        Assert.Empty(await store.ListSettledAsync(At.AddMinutes(31), 10, CancellationToken.None));
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(
            $"{token},{token}:1",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(MediaBurstKey, N',') WITHIN GROUP (ORDER BY TimestampUtc) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task AMessageNamesTheCasesItStandsLinkedToAndTheBurstReadsThemByMessage()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var kase = await SeedCaseAsync(database, 61);
        await ApplyAsync(database, Image("l-1", At), Image("l-2", At.AddSeconds(10)), Image("l-3", At.AddMinutes(10)));
        await ReadyAsync(database, wanted: true);
        await LinkAsync(database, kase, "l-1");
        await LinkAsync(database, kase, "l-3");
        await LinkAsync(database, kase, "l-2", ended: true);

        var bursts = await StoreOf(database).ListSettledAsync(At.AddHours(1), 10, CancellationToken.None);

        var first = bursts[0];
        Assert.Equal(["l-1", "l-2"], await Task.WhenAll(first.Images.Select(image => ProviderIdAsync(database, image.MessageId))));
        Assert.Equal(kase, Assert.Single(first.LinkedCaseIds[first.Images[0].MessageId]));
        Assert.Empty(first.LinkedCaseIds[first.Images[1].MessageId]);
        Assert.Equal(kase, Assert.Single(Assert.Single(bursts[1].LinkedCaseIds.Values)));
        Assert.Null(WhatsAppBurstIntake.DeclaredCase([.. first.LinkedCaseIds.Values]));
        Assert.Equal(kase, WhatsAppBurstIntake.DeclaredCase([.. bursts[1].LinkedCaseIds.Values]));
    }

    [Fact]
    public async Task AMessageKeepsTheReceiptItsTokenNamesOnceThatReceiptExistsAndNeverAnotherChannelsOrASkippedOne()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("r-1", At), Image("r-2", At.AddSeconds(10)), Image("r-3", At.AddMinutes(10)));
        await ReadyAsync(database, wanted: true);
        var store = StoreOf(database);
        var bursts = await store.ListSettledAsync(At.AddHours(1), 10, CancellationToken.None);
        var burst = bursts[0];
        var token = WhatsAppBurstIntake.GroupToken(burst.FirstMessageId);
        await store.MarkSubmittedAsync(
            [
                new(burst.Images[0].MessageId, token),
                new(burst.Images[1].MessageId, token + ":1"),
                new(bursts[1].Images[0].MessageId, WhatsAppBurstIntake.SkippedKey)
            ],
            At.AddHours(1),
            CancellationToken.None);
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));

        await AddReceiptAsync(database, "whatsapp", token);
        await AddReceiptAsync(database, "manual_upload", token + ":1");
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        await AddReceiptAsync(database, "whatsapp", token + ":1");
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(0, await store.LinkReceiptsAsync(10, CancellationToken.None));

        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE IntakeReceiptId IS NOT NULL AND MediaBurstKey IN (N'" + token + "', N'" + token + ":1')"));
        Assert.Equal(
            token,
            await database.ScalarAsync<string>(
                "SELECT TOP 1 r.ExternalReceiptToken FROM RetainedWhatsAppMessages m JOIN IntakeReceipts r ON r.Id = m.IntakeReceiptId WHERE m.ProviderMessageId = N'r-1'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'" + WhatsAppBurstIntake.SkippedKey + "' AND IntakeReceiptId IS NULL"));
        Assert.Empty(await store.ListSettledAsync(At.AddHours(2), 10, CancellationToken.None));
    }

    [Fact]
    public async Task SkippedMembersWithStagedOrProcessedReceiptsSurvivePurgeUntilLinking()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAtAsync(database, At.AddDays(-30),
            Image("processed-member", At.AddDays(-30)),
            Image("staged-member", At.AddDays(-30).AddSeconds(1)),
            Image("no-receipt-member", At.AddDays(-30).AddSeconds(2)));
        var ids = new[]
        {
            await MessageIdAsync(database, "processed-member"),
            await MessageIdAsync(database, "staged-member"),
            await MessageIdAsync(database, "no-receipt-member")
        };
        var chatId = await ChatIdAsync(database);
        var tokens = ids.Select((id, index) => WhatsAppBurstIntake.MemberToken(ids[0], index)).ToArray();
        var keys = new[]
        {
            WhatsAppMediaKeys.KeyOf(new string('A', 64)),
            WhatsAppMediaKeys.KeyOf(new string('B', 64)),
            WhatsAppMediaKeys.KeyOf(new string('C', 64))
        };
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new WhatsAppBurstClaimEntity
            {
                FirstMessageId = ids[0], ChatId = chatId, SubmissionToken = "skipped-group",
                State = WhatsAppBurstClaimStates.Pending, ClaimedAtUtc = At, FirstTimestampUtc = At
            });
            for (var index = 0; index < ids.Length; index++)
            {
                context.Add(new WhatsAppBurstClaimMemberEntity
                {
                    MessageId = ids[index], FirstMessageId = ids[0], Ordinal = index,
                    MemberToken = tokens[index], TimestampUtc = At.AddSeconds(index),
                    StagedBlobKey = keys[index], MimeType = "image/jpeg", FileName = "image.jpg"
                });
            }
            context.IntakeStagedReceipts.Add(new IntakeStagedReceiptEntity
            {
                Id = Guid.NewGuid(), SourceFileName = "staged.jpg", MediaType = "image/jpeg", SourceLength = 1,
                SourceHash = new string('D', 64), SourceChannel = "whatsapp", ExternalReceiptToken = tokens[1],
                ReceivedAtUtc = At, Actor = "reader", StorageKey = "staged/receipt", StagedAtUtc = At
            });
            await context.SaveChangesAsync();
        }
        await AddReceiptAsync(database, "whatsapp", tokens[0]);
        var staging = new InMemoryStaging();
        foreach (var key in keys)
        {
            await staging.StoreAsync(key[WhatsAppMediaKeys.Prefix.Length..], ReceiptBytes, "image/jpeg", CancellationToken.None);
        }
        await database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET MediaBurstKey = CASE ProviderMessageId " +
            "WHEN N'processed-member' THEN N'" + tokens[0] + "' " +
            "WHEN N'staged-member' THEN N'" + tokens[1] + "' " +
            "ELSE N'" + tokens[2] + "' END, " +
            "StagedBlobKey = CASE ProviderMessageId " +
            "WHEN N'processed-member' THEN N'" + keys[0] + "' " +
            "WHEN N'staged-member' THEN N'" + keys[1] + "' " +
            "ELSE N'" + keys[2] + "' END");

        var store = StoreOf(database);
        await store.AbandonClaimAsSkippedAsync(ids[0], At, await PendingClaimAsync(store, ids[0]), CancellationToken.None);
        Assert.Equal(tokens[0], await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'processed-member'"));
        Assert.Equal(tokens[1], await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'staged-member'"));
        Assert.Equal(WhatsAppBurstIntake.SkippedKey, await database.ScalarAsync<string>(
            "SELECT MediaBurstKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'no-receipt-member'"));

        var purger = new PurgeExpiredWhatsAppData(WhatsAppStoreOf(database), staging, new FixedTimeProvider(At));
        var purged = await purger.ExecuteAsync(CancellationToken.None);
        Assert.Equal(new WhatsAppPurgeSummary(1, 1), purged);
        Assert.Equal(2, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId IN (N'processed-member', N'staged-member')"));
        Assert.NotNull(await staging.ReadAsync(keys[0], CancellationToken.None));
        Assert.NotNull(await staging.ReadAsync(keys[1], CancellationToken.None));
        Assert.Null(await staging.ReadAsync(keys[2], CancellationToken.None));

        // The processed receipt is linkable immediately, while the staged one
        // remains protected until intake records its processed counterpart.
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'processed-member' AND IntakeReceiptId IS NOT NULL"));
        await AddReceiptAsync(database, "whatsapp", tokens[1]);
        Assert.Equal(1, await store.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>(
            "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'staged-member' AND IntakeReceiptId IS NOT NULL"));
    }

    [Fact]
    public async Task OverlappingConcurrentClaimsAndLateEarlierMessageYieldOneReceiptPerMessage()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            await ApplyAsync(
                database,
                Image("race-a", At),
                Image("race-b", At.AddSeconds(10)),
                Image("race-c", At.AddSeconds(20)));
            await EnableChatMediaAsync(database);

            var staging = new InMemoryStaging();
            var keyA = await StageAsync(database, staging, "default", "race-a", 'A', 1, At);
            var keyB = await StageAsync(database, staging, "default", "race-b", 'B', 2, At.AddSeconds(10));
            var keyC = await StageAsync(database, staging, "default", "race-c", 'C', 3, At.AddSeconds(20));

            var chatId = await ChatIdAsync(database);
            var idA = await MessageIdAsync(database, "race-a");
            var idB = await MessageIdAsync(database, "race-b");
            var idC = await MessageIdAsync(database, "race-c");

            var claimBc = new WhatsAppBurstClaim(
                idB,
                chatId,
                WhatsAppBurstIntake.GroupToken(idB),
                null,
                At.AddSeconds(10),
                [
                    new(idB, 0, WhatsAppBurstIntake.MemberToken(idB, 0), At.AddSeconds(10), keyB, "image/jpeg", "b.jpg"),
                    new(idC, 1, WhatsAppBurstIntake.MemberToken(idB, 1), At.AddSeconds(20), keyC, "image/jpeg", "c.jpg")
                ]);
            var claimAbc = new WhatsAppBurstClaim(
                idA,
                chatId,
                WhatsAppBurstIntake.GroupToken(idA),
                null,
                At,
                [
                    new(idA, 0, WhatsAppBurstIntake.MemberToken(idA, 0), At, keyA, "image/jpeg", "a.jpg"),
                    new(idB, 1, WhatsAppBurstIntake.MemberToken(idA, 1), At.AddSeconds(10), keyB, "image/jpeg", "b.jpg"),
                    new(idC, 2, WhatsAppBurstIntake.MemberToken(idA, 2), At.AddSeconds(20), keyC, "image/jpeg", "c.jpg")
                ]);

            var results = await Task.WhenAll(
                StoreOf(database).ClaimAsync(claimBc, At.AddMinutes(10), CancellationToken.None),
                StoreOf(database).ClaimAsync(claimAbc, At.AddMinutes(10), CancellationToken.None));

            var winner = Assert.Single(results, item => item is not null);
            var bcWon = winner!.FirstMessageId == idB;

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(15)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(bcWon ? 2 : 1, summary.Bursts);
                Assert.Equal(3, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                3,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                3,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                bcWon ? 2 : 1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(
                3,
                await database.ScalarAsync<int>(
                    """
                    SELECT COUNT(*)
                    FROM RetainedWhatsAppMessages m
                    JOIN IntakeStagedReceipts r
                        ON r.SourceChannel = N'whatsapp' AND r.ExternalReceiptToken = m.MediaBurstKey
                    """));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task CrashAfterFirstReceiptAndAfterPublicationWithLateEarlierMessageReplaysOriginalMembership()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            var declaredCaseId = await SeedCaseAsync(database, 71);
            var conflictingCaseId = await SeedCaseAsync(database, 72);
            await ApplyAtAsync(
                database,
                At.AddSeconds(30),
                Image("part-b", At.AddSeconds(20)),
                Image("part-c", At.AddSeconds(30)));
            await EnableChatMediaAsync(database);
            await LinkAsync(database, declaredCaseId, "part-b");
            await LinkAsync(database, declaredCaseId, "part-c");

            var staging = new InMemoryStaging();
            await StageAsync(database, staging, "reader-1", "part-b", '1', 11, At.AddSeconds(20));
            await StageAsync(database, staging, "reader-1", "part-c", '2', 12, At.AddSeconds(30));

            var idB = await MessageIdAsync(database, "part-b");
            var tokenB = WhatsAppBurstIntake.GroupToken(idB);

            // Part A: crash after member 0 (part-b) is durably received and before member 1 (part-c).
            await using (var scope = database.CreateAsyncScope())
            {
                var failingSubmission = new FailOnReceiveCallSubmission(
                    scope.ServiceProvider.GetRequiredService<IIntakeSubmission>(),
                    failOnCall: 2);
                var grouped = new SubmitGroupedIntake(
                    failingSubmission,
                    scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                    new FixedTimeProvider(At.AddMinutes(10)));
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    grouped,
                    new FixedTimeProvider(At.AddMinutes(10)));
                await Assert.ThrowsAsync<IOException>(() => settle.ExecuteAsync(10, CancellationToken.None));
            }

            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroupMembers"));

            // Before retry, a second reader delivers an earlier message part-a, and a second Case link
            // is added to part-b (which would clear DeclaredCase if the burst were recomputed).
            await ApplyAsReaderAsync(database, "reader-2", At.AddMinutes(11), Image("part-a", At));
            await StageAsync(database, staging, "reader-2", "part-a", '3', 13, At.AddMinutes(11));
            await LinkAsync(database, conflictingCaseId, "part-b", operationKey: "key-part-b-second");

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(15)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(2, summary.Bursts);
                Assert.Equal(3, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            var idA = await MessageIdAsync(database, "part-a");
            var tokenA = WhatsAppBurstIntake.GroupToken(idA);
            Assert.Equal(
                3,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                2,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeSubmissionGroups WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                2,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM IntakeStagedReceipts WHERE DeclaredCaseId = '{declaredCaseId:D}' AND ExternalReceiptToken IN (N'{tokenB}', N'{tokenB}:1')"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM IntakeStagedReceipts WHERE ExternalReceiptToken = N'{tokenA}'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));

            // Part B: crash after grouped submission publishes all members and before CompleteClaimAsync.
            await ApplyAsReaderAsync(
                database,
                "reader-1",
                At.AddHours(2),
                Image("pub-d", At.AddHours(2).AddSeconds(20)),
                Image("pub-e", At.AddHours(2).AddSeconds(30)));
            await StageAsync(database, staging, "reader-1", "pub-d", '4', 14, At.AddHours(2));
            await StageAsync(database, staging, "reader-1", "pub-e", '5', 15, At.AddHours(2));

            await using (var scope = database.CreateAsyncScope())
            {
                var failAfterSubmit = new ThrowAfterGroupedSubmit(
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>());
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    failAfterSubmit,
                    new FixedTimeProvider(At.AddHours(2).AddMinutes(10)));
                await Assert.ThrowsAsync<IOException>(() => settle.ExecuteAsync(10, CancellationToken.None));
            }

            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                5,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));

            // Earlier message arrives from another reader before the pending claim replays.
            await ApplyAsReaderAsync(database, "reader-2", At.AddHours(2).AddMinutes(11), Image("pub-d0", At.AddHours(2)));
            await StageAsync(database, staging, "reader-2", "pub-d0", '6', 16, At.AddHours(2).AddMinutes(11));

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddHours(2).AddMinutes(15)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(2, summary.Bursts);
                Assert.Equal(3, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                6,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                4,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task SeparateMessagesWithIdenticalBytesProduceSeparateReceiptsAndPendingClaimsSurvivePurge()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            await ApplyAsync(
                database,
                Image("same-1", At),
                Image("same-2", At.AddSeconds(10)));
            await EnableChatMediaAsync(database);

            var staging = new InMemoryStaging();
            await StageAsync(database, staging, "default", "same-1", 'A', 42, At);
            await StageAsync(database, staging, "default", "same-2", 'A', 42, At.AddSeconds(10));

            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(10)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(2, summary.Images);
            }

            Assert.Equal(
                2,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));

            // An expired message belonging to a pending claim is kept from retention purge until skipped.
            await ApplyAtAsync(database, At.AddDays(-60), Image("old-claimed", At.AddDays(-60)));
            var oldKey = await StageAsync(database, staging, "default", "old-claimed", 'F', 99, At.AddDays(-60));
            var chatId = await ChatIdAsync(database);
            var oldId = await MessageIdAsync(database, "old-claimed");
            var burstStore = StoreOf(database);
            var whatsAppStore = WhatsAppStoreOf(database);

            var claimed = await burstStore.ClaimAsync(
                new(
                    oldId,
                    chatId,
                    WhatsAppBurstIntake.GroupToken(oldId),
                    null,
                    At.AddDays(-60),
                    [new(oldId, 0, WhatsAppBurstIntake.MemberToken(oldId, 0), At.AddDays(-60), oldKey, "image/jpeg", "old.jpg")]),
                At,
                CancellationToken.None);
            Assert.NotNull(claimed);

            var blockedPurge = await whatsAppStore.PurgeExpiredAsync(At.AddDays(-30), 20, CancellationToken.None);
            Assert.Equal(0, blockedPurge.DeletedMessages);
            Assert.Empty(blockedPurge.UnreferencedMediaKeys);
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'old-claimed'"));

            await burstStore.AbandonClaimAsSkippedAsync(oldId, At, await PendingClaimAsync(burstStore, oldId), CancellationToken.None);

            var skippedPurge = await whatsAppStore.PurgeExpiredAsync(At.AddDays(-30), 20, CancellationToken.None);
            Assert.Equal(1, skippedPurge.DeletedMessages);
            Assert.Contains(oldKey, skippedPurge.UnreferencedMediaKeys);
            Assert.Equal(
                0,
                await database.ScalarAsync<int>($"SELECT COUNT(*) FROM WhatsAppBurstClaimMembers WHERE MessageId = '{oldId:D}'"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>($"SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE FirstMessageId = '{oldId:D}' AND State = N'Skipped'"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task PurgeFinalLeaseCheckProtectsLatePendingClaimAndRejectsStaleKey()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var store = WhatsAppStoreOf(database);
        var bursts = StoreOf(database);
        var oldKey = WhatsAppMediaKeys.KeyOf(new string('D', 64));
        await ApplyAtAsync(database, At.AddDays(-60), Image("expired-sharer", At.AddDays(-60)));
        await ReadyAsync(database, wanted: true);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'D', 64) WHERE ProviderMessageId = N'expired-sharer'");

        // Purge has selected the key for deletion, but has not yet acquired its lease.
        var selected = await store.PurgeExpiredAsync(At.AddDays(-30), 20, CancellationToken.None);
        Assert.Contains(oldKey, selected.UnreferencedMediaKeys);

        await ApplyAtAsync(database, At, Image("later-claim", At));
        await ReadyAsync(database, wanted: true);
        var messageId = await MessageIdAsync(database, "later-claim");
        var chatId = await ChatIdAsync(database);
        var claim = new WhatsAppBurstClaim(
            messageId, chatId, WhatsAppBurstIntake.GroupToken(messageId), null, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, oldKey, "image/jpeg", "image.jpg")]);

        // A listing of oldKey must not freeze it after the message has already changed.
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'E', 64) WHERE ProviderMessageId = N'later-claim'");
        Assert.Null(await bursts.ClaimAsync(claim, At.AddMinutes(1), CancellationToken.None));
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'D', 64) WHERE ProviderMessageId = N'later-claim'");
        Assert.NotNull(await bursts.ClaimAsync(claim, At.AddMinutes(2), CancellationToken.None));
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'E', 64) WHERE ProviderMessageId = N'later-claim'");

        await using var lease = await store.AcquireMediaLeaseAsync(oldKey, CancellationToken.None);
        Assert.True(await store.IsMediaReferencedAsync(oldKey, CancellationToken.None));
    }

    [Fact]
    public async Task SourceResolutionReadsBothClaimedBurstsAndHistoricalUnclaimedTokens()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("hist-1", At),
            Image("hist-2", At.AddSeconds(10)),
            Image("claim-1", At.AddMinutes(10)),
            Image("claim-2", At.AddMinutes(10).AddSeconds(10)));
        await ReadyAsync(database, wanted: true);

        var chatId = await ChatIdAsync(database);
        var hist1 = await MessageIdAsync(database, "hist-1");
        var hist2 = await MessageIdAsync(database, "hist-2");
        var claim1 = await MessageIdAsync(database, "claim-1");
        var claim2 = await MessageIdAsync(database, "claim-2");
        var histToken = WhatsAppBurstIntake.GroupToken(hist1);
        var claimToken = WhatsAppBurstIntake.GroupToken(claim1);
        var store = StoreOf(database);

        await store.MarkSubmittedAsync(
            [new(hist1, histToken), new(hist2, histToken + ":1")],
            At.AddMinutes(5),
            CancellationToken.None);
        var key = WhatsAppMediaKeys.KeyOf(new string('D', 64));
        var claimed = await store.ClaimAsync(
            new(
                claim1,
                chatId,
                claimToken,
                null,
                At.AddMinutes(10),
                [
                    new(claim1, 0, claimToken, At.AddMinutes(10), key, "image/jpeg", "c1.jpg"),
                    new(claim2, 1, claimToken + ":1", At.AddMinutes(10).AddSeconds(10), key, "image/jpeg", "c2.jpg")
                ]),
            At.AddMinutes(15),
            CancellationToken.None);
        Assert.NotNull(claimed);
        await store.CompleteClaimAsync(claim1, At.AddMinutes(15), await PendingClaimAsync(store, claim1), CancellationToken.None);

        await using var context = await database.CreateContextAsync();
        var historical = await EfImageSourceResolution.ResolveAsync(context, [histToken, histToken + ":1"], CancellationToken.None);
        var claimedResolved = await EfImageSourceResolution.ResolveAsync(context, [claimToken, claimToken + ":1"], CancellationToken.None);

        Assert.Equal([hist1, hist2], historical.Select(item => item.Id).ToArray());
        Assert.Equal(chatId, EfImageSourceResolution.ChatOf(historical, histToken));
        Assert.Equal([claim1, claim2], claimedResolved.Select(item => item.Id).ToArray());
        Assert.Equal(chatId, EfImageSourceResolution.ChatOf(claimedResolved, claimToken));
    }

    [Fact]
    public async Task CrashAfterFirstReceiptWithTemporarilyMissingFilePreservesLinksProgressesOtherBurstsAndRecoversOnSameHashRetry()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            byte[] restoredBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 22];
            var restoredHashHex = Convert.ToHexString(SHA256.HashData(restoredBytes));
            var restoredFileHash = Convert.ToBase64String(Convert.FromHexString(restoredHashHex));
            await ApplyAtAsync(
                database,
                At.AddSeconds(20),
                Image("gap-b", At.AddSeconds(10)),
                Image("gap-c", At.AddSeconds(20)) with
                {
                    FileHash = restoredFileHash,
                    IsMediaLocallyCached = false
                });
            await EnableChatMediaAsync(database);

            var staging = new InMemoryStaging();
            await StageAsync(database, staging, "reader-1", "gap-b", '1', 21, At.AddSeconds(10));
            var keyC = await StageContentAsync(
                database, staging, "reader-1", "gap-c", restoredBytes, At.AddSeconds(20));

            var idB = await MessageIdAsync(database, "gap-b");
            var idC = await MessageIdAsync(database, "gap-c");
            var tokenB = WhatsAppBurstIntake.GroupToken(idB);
            var tokenC = WhatsAppBurstIntake.MemberToken(idB, 1);

            // Crash after member 0 (gap-b) is durably received and before member 1 (gap-c).
            await using (var scope = database.CreateAsyncScope())
            {
                var failingSubmission = new FailOnReceiveCallSubmission(
                    scope.ServiceProvider.GetRequiredService<IIntakeSubmission>(),
                    failOnCall: 2);
                var grouped = new SubmitGroupedIntake(
                    failingSubmission,
                    scope.ServiceProvider.GetRequiredService<IIntakeSubmissionGroupStore>(),
                    new FixedTimeProvider(At.AddMinutes(10)));
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    grouped,
                    new FixedTimeProvider(At.AddMinutes(10)));
                await Assert.ThrowsAsync<IOException>(() => settle.ExecuteAsync(10, CancellationToken.None));
            }

            // Member 0's processed receipt already exists, member 1's staged file is temporarily missing,
            // and an unrelated burst is ready to settle.
            await AddReceiptAsync(database, "whatsapp", tokenB);
            await staging.DeleteAsync(keyC, CancellationToken.None);
            await ApplyAtAsync(
                database,
                At.AddMinutes(5),
                Image("other-x", At.AddMinutes(5)) with { AuthorJid = "447700900777@s.whatsapp.net" });
            await StageAsync(database, staging, "reader-1", "other-x", '3', 23, At.AddMinutes(5));

            // Even at maximumBursts = 1, the temporarily unavailable claim stays Pending,
            // preserves member 0's MediaBurstKey so LinkReceiptsAsync links its receipt,
            // and lets the unrelated burst progress.
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(15)));
                var summary = await settle.ExecuteAsync(1, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(1, summary.Images);
                Assert.Equal(1, summary.Receipts);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-b' AND MediaBurstKey = N'{tokenB}' AND IntakeReceiptId IS NOT NULL"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-c' AND MediaBurstKey = N'{tokenC}' AND IntakeReceiptId IS NULL"));
            Assert.Equal(
                2,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));

            // Instructions ask the cached reader for gap-c's frozen hash.
            // Its same-hash PUT restores the object; the retry recovers the
            // incomplete claim under original identities without duplicating
            // the already-published receipt for gap-b.
            var whatsAppStore = WhatsAppStoreOf(database, staging);
            var staleRecoveryTarget = await whatsAppStore.FindMediaTargetAsync("gap-c", CancellationToken.None);
            Assert.Equal(keyC, staleRecoveryTarget!.FrozenStagedBlobKey);

            // A newer upload has become the message's current attachment after
            // the recovery lookup. Recovery must restore A without replacing B.
            byte[] currentBytes = [0xFF, 0xD8, 0xFF, 0xE1, 0x01, 0x02, 0x03];
            var currentHashHex = Convert.ToHexString(SHA256.HashData(currentBytes));
            var currentFileHash = Convert.ToBase64String(Convert.FromHexString(currentHashHex));
            await database.ExecuteAsync(
                "UPDATE RetainedWhatsAppMessages SET FileHash = NULL, StagedBlobKey = NULL, StagedBlobSha256 = NULL WHERE ProviderMessageId = N'gap-c'");
            var currentStage = new StageWhatsAppMedia(
                WhatsAppStoreOf(database, staging), staging, new FixedTimeProvider(At.AddMinutes(16)));
            var currentKey = string.Empty;
            var instructions = await whatsAppStore.GetInstructionsAsync("reader-1", CancellationToken.None);
            var requested = Assert.Single(instructions.RequestedMedia);
            Assert.Equal("gap-c", requested.ProviderMessageId);
            Assert.Equal(restoredFileHash, requested.FileHash);
            var interleavedStore = new WhatsAppIngestPersistenceTests.PausingPurgeStore(whatsAppStore, async () =>
            {
                var currentUpload = await currentStage.ExecuteAsync(
                    "reader-3", "gap-c", "image/jpeg", currentFileHash, currentHashHex,
                    currentBytes, CancellationToken.None);
                Assert.Equal(WhatsAppMediaOutcome.Stored, currentUpload.Outcome);
                currentKey = currentUpload.StorageKey!;
            });
            var stage = new StageWhatsAppMedia(interleavedStore, staging, new FixedTimeProvider(At.AddMinutes(16)));
            var frozenUpload = await stage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", restoredFileHash, restoredHashHex,
                restoredBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.Stored, frozenUpload.Outcome);
            Assert.Equal(keyC, frozenUpload.StorageKey);
            Assert.Equal(currentKey, await database.ScalarAsync<string>(
                "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-c'"));
            Assert.Equal(currentBytes, (await staging.ReadAsync(
                (await new EfWhatsAppReads(Factory(database)).FindMediaAsync(idC, CancellationToken.None))!.StorageKey,
                CancellationToken.None))!.Value.ToArray());
            await database.ExecuteAsync(
                "UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");
            instructions = await whatsAppStore.GetInstructionsAsync("reader-1", CancellationToken.None);
            Assert.DoesNotContain(instructions.RequestedMedia, item => item.ProviderMessageId == "gap-c"
                && item.FileHash == restoredFileHash);
            var nonFrozen = await currentStage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", currentFileHash, currentHashHex,
                currentBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.Stored, nonFrozen.Outcome);

            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
            var ineligibleCurrent = await currentStage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", currentFileHash, currentHashHex,
                currentBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.HashMismatch, ineligibleCurrent.Outcome);
            byte[] wrongBytes = [1, 2, 3];
            var wrongHash = Convert.ToHexString(SHA256.HashData(wrongBytes));
            var wrongFileHash = Convert.ToBase64String(Convert.FromHexString(wrongHash));
            var refused = await currentStage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", wrongFileHash, wrongHash,
                wrongBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.HashMismatch, refused.Outcome);
            var restored = await currentStage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", restoredFileHash, restoredHashHex,
                restoredBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.Stored, restored.Outcome);
            Assert.Equal(keyC, restored.StorageKey);
            Assert.Equal(restoredBytes, (await staging.ReadAsync(keyC, CancellationToken.None))!.Value.ToArray());
            Assert.Equal(
                currentKey,
                await database.ScalarAsync<string>(
                    "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-c'"));
            Assert.Equal(
                currentBytes,
                (await staging.ReadAsync((await new EfWhatsAppReads(Factory(database)).FindMediaAsync(idC, CancellationToken.None))!.StorageKey, CancellationToken.None))!.Value.ToArray());
            await using (var context = await database.CreateContextAsync())
            {
                Assert.True(await context.Set<WhatsAppMediaReaderObservationEntity>().AnyAsync(item =>
                    item.MessageId == idC && item.ReaderId == "reader-3" && item.Sha256 == currentHashHex));
                Assert.True(await context.Set<WhatsAppMediaReaderObservationEntity>().AnyAsync(item =>
                    item.MessageId == idC && item.ReaderId == "reader-2" && item.Sha256 == restoredHashHex));
            }
            Assert.True(await whatsAppStore.RecordStagedMediaAsync(
                "reader-2", "gap-c", keyC, restoredHashHex, restoredBytes.Length,
                At.AddMinutes(16), CancellationToken.None, staleRecoveryTarget.FrozenStagedBlobKey));
            Assert.Equal(
                currentKey,
                await database.ScalarAsync<string>(
                    "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-c'"));

            // When current and frozen identities agree, an empty current
            // pointer is filled by the one PUT satisfying both rules.
            await database.ExecuteAsync(
                $"UPDATE RetainedWhatsAppMessages SET FileHash = N'{restoredFileHash}', StagedBlobKey = NULL, StagedBlobSha256 = NULL WHERE ProviderMessageId = N'gap-c'");
            await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");
            var sameCurrentAndFrozen = await currentStage.ExecuteAsync(
                "reader-2", "gap-c", "image/jpeg", restoredFileHash, restoredHashHex,
                restoredBytes, CancellationToken.None);
            Assert.Equal(WhatsAppMediaOutcome.Stored, sameCurrentAndFrozen.Outcome);
            Assert.Equal(
                keyC,
                await database.ScalarAsync<string>(
                    "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'gap-c'"));

            Assert.Equal(
                keyC,
                await database.ScalarAsync<string>(
                    $"SELECT StagedBlobKey FROM WhatsAppBurstClaimMembers WHERE FirstMessageId = '{idB:D}' AND Ordinal = 1"));
            Assert.Equal(
                tokenC,
                await database.ScalarAsync<string>(
                    $"SELECT MemberToken FROM WhatsAppBurstClaimMembers WHERE FirstMessageId = '{idB:D}' AND Ordinal = 1"));
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(20)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(2, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            await AddReceiptAsync(database, "whatsapp", tokenC);
            Assert.Equal(1, await StoreOf(database).LinkReceiptsAsync(10, CancellationToken.None));

            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                2,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(
                3,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Empty((await whatsAppStore.GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia);
            Assert.Equal(
                2,
                await database.ScalarAsync<int>(
                    "SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE ProviderMessageId IN (N'gap-b', N'gap-c') AND IntakeReceiptId IS NOT NULL"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task FrozenUploadLosingItsClaimCleansUpUnreferencedBytes()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] bytes = [0xFF, 0xD8, 0xFF, 42];
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var fileHash = Convert.ToBase64String(Convert.FromHexString(digest));
        await ApplyAsync(database, Image("lost-claim", At) with { FileHash = fileHash });
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "reader-1", "lost-claim", bytes, At);
        var messageId = await MessageIdAsync(database, "lost-claim");
        var chatId = await ChatIdAsync(database);
        var burst = new WhatsAppBurstClaim(messageId, chatId, WhatsAppBurstIntake.GroupToken(messageId), null, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, key, "image/jpeg", "lost.jpg")]);
        var burstStore = StoreOf(database);
        Assert.NotNull(await burstStore.ClaimAsync(burst, At, CancellationToken.None));
        await burstStore.DeferPendingClaimAsync(messageId, At, CancellationToken.None);
        await database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 0");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = NULL, StagedBlobSha256 = NULL WHERE ProviderMessageId = N'lost-claim'");
        await staging.DeleteAsync(key, CancellationToken.None);
        var store = WhatsAppStoreOf(database, staging);
        var paused = new WhatsAppIngestPersistenceTests.PausingPurgeStore(store,
            async () => await burstStore.AbandonClaimAsSkippedAsync(messageId, At, await PendingClaimAsync(burstStore, messageId), CancellationToken.None));
        var result = await new StageWhatsAppMedia(paused, staging, new FixedTimeProvider(At))
            .ExecuteAsync("reader-2", "lost-claim", "image/jpeg", fileHash, digest, bytes, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.UnknownMessage, result.Outcome);
        Assert.Null(await staging.ReadAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task LateFrozenUploadDoesNotReplaceNewCurrentFileAfterClaimCompletion()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] original = [0xFF, 0xD8, 0xFF, 43];
        byte[] current = [0xFF, 0xD8, 0xFF, 44];
        var originalDigest = Convert.ToHexString(SHA256.HashData(original));
        var originalHash = Convert.ToBase64String(Convert.FromHexString(originalDigest));
        var currentDigest = Convert.ToHexString(SHA256.HashData(current));
        var currentHash = Convert.ToBase64String(Convert.FromHexString(currentDigest));
        await ApplyAsync(database, Image("ending-claim", At));
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "reader-1", "ending-claim", original, At);
        var messageId = await MessageIdAsync(database, "ending-claim");
        var chatId = await ChatIdAsync(database);
        var burst = new WhatsAppBurstClaim(messageId, chatId, WhatsAppBurstIntake.GroupToken(messageId), null, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, key, "image/jpeg", "ending.jpg")]);
        var bursts = StoreOf(database);
        Assert.NotNull(await bursts.ClaimAsync(burst, At, CancellationToken.None));
        await bursts.DeferPendingClaimAsync(messageId, At, CancellationToken.None);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET FileHash = NULL, StagedBlobKey = NULL, StagedBlobSha256 = NULL WHERE ProviderMessageId = N'ending-claim'");
        await staging.DeleteAsync(key, CancellationToken.None);
        var store = WhatsAppStoreOf(database, staging);
        var currentStage = new StageWhatsAppMedia(store, staging, new FixedTimeProvider(At));
        var published = await currentStage.ExecuteAsync("reader-3", "ending-claim", "image/jpeg",
            currentHash, currentDigest, current, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, published.Outcome);
        var firstRestore = await currentStage.ExecuteAsync("reader-1", "ending-claim", "image/jpeg",
            originalHash, originalDigest, original, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, firstRestore.Outcome);
        await bursts.CompleteClaimAsync(messageId, At, await PendingClaimAsync(bursts, messageId), CancellationToken.None);
        Assert.Equal(WhatsAppMediaKeys.KeyOf(currentDigest), await database.ScalarAsync<string>(
            "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'ending-claim'"));
        var lateReader = await currentStage.ExecuteAsync("reader-4", "ending-claim", "image/jpeg",
            originalHash, originalDigest, original, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.UnknownMessage, lateReader.Outcome);
        Assert.Equal(WhatsAppMediaKeys.KeyOf(currentDigest), await database.ScalarAsync<string>(
            "SELECT StagedBlobKey FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'ending-claim'"));
        Assert.Equal(current, (await staging.ReadAsync(
            (await new EfWhatsAppReads(Factory(database)).FindMediaAsync(messageId, CancellationToken.None))!.StorageKey,
            CancellationToken.None))!.Value.ToArray());
        await ApplyAsync(database, Image("ending-claim", At) with { FileHash = originalHash });
        var currentAgain = await currentStage.ExecuteAsync("reader-5", "ending-claim", "image/jpeg",
            originalHash, originalDigest, original, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, currentAgain.Outcome);
        Assert.Equal(original, (await staging.ReadAsync(
            (await new EfWhatsAppReads(Factory(database)).FindMediaAsync(messageId, CancellationToken.None))!.StorageKey,
            CancellationToken.None))!.Value.ToArray());
    }

    [Fact]
    public async Task ExplicitCurrentHashPublishesWhenFrozenClaimCompletesDuringPut()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] original = [0xFF, 0xD8, 0xFF, 45];
        byte[] current = [0xFF, 0xD8, 0xFF, 46];
        var originalDigest = Convert.ToHexString(SHA256.HashData(original));
        var originalHash = Convert.ToBase64String(Convert.FromHexString(originalDigest));
        var currentDigest = Convert.ToHexString(SHA256.HashData(current));
        var currentHash = Convert.ToBase64String(Convert.FromHexString(currentDigest));
        await ApplyAsync(database, Image("current-on-completion", At));
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "reader-1", "current-on-completion", original, At);
        var messageId = await MessageIdAsync(database, "current-on-completion");
        var chatId = await ChatIdAsync(database);
        var burst = new WhatsAppBurstClaim(messageId, chatId, WhatsAppBurstIntake.GroupToken(messageId), null, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, key, "image/jpeg", "current.jpg")]);
        var bursts = StoreOf(database);
        Assert.NotNull(await bursts.ClaimAsync(burst, At, CancellationToken.None));
        await bursts.DeferPendingClaimAsync(messageId, At, CancellationToken.None);
        var store = WhatsAppStoreOf(database, staging);
        var stage = new StageWhatsAppMedia(store, staging, new FixedTimeProvider(At));
        var published = await stage.ExecuteAsync("reader-2", "current-on-completion", "image/jpeg",
            currentHash, currentDigest, current, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, published.Outcome);
        await ApplyAsync(database, Image("current-on-completion", At) with { FileHash = originalHash });
        var paused = new WhatsAppIngestPersistenceTests.PausingPurgeStore(store,
            async () => await bursts.CompleteClaimAsync(messageId, At, await PendingClaimAsync(bursts, messageId), CancellationToken.None));
        var result = await new StageWhatsAppMedia(paused, staging, new FixedTimeProvider(At))
            .ExecuteAsync("reader-3", "current-on-completion", "image/jpeg", originalHash, originalDigest, original, CancellationToken.None);
        Assert.Equal(WhatsAppMediaOutcome.Stored, result.Outcome);
        Assert.Equal(original, (await staging.ReadAsync(
            (await new EfWhatsAppReads(Factory(database)).FindMediaAsync(messageId, CancellationToken.None))!.StorageKey,
            CancellationToken.None))!.Value.ToArray());
    }

    [Fact]
    public async Task RecoveryProbesClaimMembersAndLeavesRoomForALinkedFile()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services => services.AddWhatsAppBridgeState());
        var staging = new InMemoryStaging();
        var messages = new List<WhatsAppMessageInput>();
        var memberFiles = new List<(int Group, int Ordinal, string ProviderId, byte[] Content, string Hash)>();
        for (var group = 0; group < 6; group++)
        {
            for (var ordinal = 0; ordinal < 20; ordinal++)
            {
                var providerId = $"recovery-{group:D2}-{ordinal:D2}";
                byte[] content = [(byte)group, (byte)ordinal, 0xFF, 0xD8, 0xFF];
                var hash = Convert.ToHexString(SHA256.HashData(content));
                memberFiles.Add((group, ordinal, providerId, content, hash));
                messages.Add(Image(providerId, At.AddSeconds(group * 100 + ordinal)) with
                {
                    FileHash = Convert.ToBase64String(Convert.FromHexString(hash)),
                    IsMediaLocallyCached = true
                });
            }
        }

        var linkedHash = new string('A', 64);
        messages.Add(Image("staff-linked-file", At.AddHours(2)) with
        {
            FileHash = Convert.ToBase64String(Convert.FromHexString(linkedHash)),
            IsMediaLocallyCached = true
        });
        await ApplyAsync(database, [.. messages]);
        await EnableChatMediaAsync(database);

        var messageIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var context = await database.CreateContextAsync())
        {
            var providerIds = messages.Select(item => item.ProviderMessageId).ToArray();
            var messageRows = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => providerIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal);
            messageIds = messageRows.ToDictionary(item => item.Key, item => item.Value.Id, StringComparer.Ordinal);
            var chatId = await context.Set<WhatsAppChatEntity>().Where(item => item.ChatJid == ChatJid)
                .Select(item => item.Id).SingleAsync();

            foreach (var group in Enumerable.Range(0, 6))
            {
                var firstId = messageIds[$"recovery-{group:D2}-00"];
                context.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
                {
                    FirstMessageId = firstId,
                    ChatId = chatId,
                    SubmissionToken = WhatsAppBurstIntake.GroupToken(firstId),
                    FirstTimestampUtc = At.AddSeconds(group * 100),
                    State = WhatsAppBurstClaimStates.Pending,
                    ClaimedAtUtc = At,
                    LastAttemptedAtUtc = At.AddMinutes(1)
                });
                foreach (var file in memberFiles.Where(item => item.Group == group))
                {
                    var messageId = messageIds[file.ProviderId];
                    var memberToken = WhatsAppBurstIntake.MemberToken(messageId, file.Ordinal);
                    var row = messageRows[file.ProviderId];
                    var key = WhatsAppMediaKeys.KeyOf(file.Hash);
                    row.StagedBlobKey = key;
                    row.StagedBlobSha256 = file.Hash;
                    row.MediaBurstKey = memberToken;
                    context.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
                    {
                        MessageId = messageId,
                        FirstMessageId = firstId,
                        Ordinal = file.Ordinal,
                        MemberToken = memberToken,
                        TimestampUtc = At.AddSeconds(group * 100 + file.Ordinal),
                        StagedBlobKey = key,
                        MimeType = "image/jpeg",
                        FileName = file.ProviderId + ".jpg"
                    });
                    await staging.StoreAsync(file.Hash, file.Content, "image/jpeg", CancellationToken.None);
                }
            }

            var principal = await SeededPrincipals.QdosAsync(context);
            var caseId = Guid.NewGuid();
            context.Add(new CaseEntity
            {
                Id = caseId,
                PrincipalId = principal.Id,
                SequenceLineageId = principal.SequenceLineageId,
                Year = 2031,
                Sequence = 92,
                Reference = "QDOS31092",
                Type = "inspection",
                InitialState = "NotReady",
                CustodyState = "confirmed",
                CreatedAtUtc = At,
                ConcurrencyToken = Guid.NewGuid()
            });
            context.AddRange(
                new CaseWorkflowEntity { CaseId = caseId, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
                new CaseDataSnapshotEntity
                {
                    WorkId = caseId, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = false, AcceptedAtUtc = At
                },
                new CaseMatchIndexEntity
                {
                    CaseId = caseId, PrincipalCode = "QDOS", MatchPolicyKey = "principal_case_match",
                    MatchPolicyVersion = 1, UpdatedAtUtc = At
                });
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = messageIds["staff-linked-file"], CaseId = caseId,
                LinkedByActor = "test", LinkedAtUtc = At, LinkReason = "test", OperationKey = "recovery-linked-file"
            });
            await context.SaveChangesAsync();
        }

        // The first file in each old claim is missing; all 19 siblings remain
        // staged. The final missing member is recoverable by explicit hash.
        foreach (var group in Enumerable.Range(0, 6))
        {
            var missing = memberFiles.Single(item => item.Group == group && item.Ordinal == 0);
            await staging.DeleteAsync(WhatsAppMediaKeys.KeyOf(missing.Hash), CancellationToken.None);
        }

        var requestCursor = new WhatsAppMediaRequestCursor();
        var store = WhatsAppStoreOf(database, staging, requestCursor);
        staging.FailExistsOnCall = 4;
        var partial = (await store.GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Equal(2, partial.Count);
        Assert.Single(partial, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));
        Assert.Contains(partial, item => item.ProviderMessageId == "staff-linked-file");

        await using (var scope = database.CreateAsyncScope())
        {
            var bridgeStates = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
            var health = RecoveryTestHealth();
            staging.FailExistsOnCall = 4;
            staging.ResetExistsCalls();
            var heartbeat = await new RecordWhatsAppHeartbeat(store, bridgeStates, new FixedTimeProvider(At))
                .ExecuteAsync("reader-heartbeat", health, CancellationToken.None);
            Assert.Contains(heartbeat.RequestedMedia, item => item.ProviderMessageId == "staff-linked-file");

            staging.FailExistsOnCall = 1;
            staging.AggregateFailure = true;
            staging.ResetExistsCalls();
            var ingestBatch = new WhatsAppIngestBatch(
                Guid.NewGuid(), false, At, health, null, null, null,
                [Image("recovery-failure-ingest", At.AddMinutes(3))], null, null, null);
            var ingest = await new IngestWhatsAppBatch(
                    store, bridgeStates, WhatsAppOwnNumbers.None, new FixedTimeProvider(At))
                .ExecuteAsync("reader-ingest", ingestBatch, CancellationToken.None);
            Assert.Equal(1, ingest.AcceptedMessages);
            Assert.Equal(0, ingest.UpdatedMessages);
            Assert.Contains(ingest.RequestedMedia, item => item.ProviderMessageId == "staff-linked-file");
            Assert.DoesNotContain(ingest.RequestedMedia, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));

            staging.FailExistsOnCall = null;
            staging.AggregateFailure = false;
            staging.BlockExistsUntilCancelled = true;
            staging.ResetExistsCalls();
            var timeoutBatch = ingestBatch with { BatchId = Guid.NewGuid(), Messages = [Image("recovery-timeout-ingest", At.AddMinutes(4))] };
            var timeoutIngest = await new IngestWhatsAppBatch(
                    store, bridgeStates, WhatsAppOwnNumbers.None, new FixedTimeProvider(At))
                .ExecuteAsync("reader-timeout", timeoutBatch, CancellationToken.None);
            Assert.Equal(1, timeoutIngest.AcceptedMessages);
            Assert.Equal(0, timeoutIngest.UpdatedMessages);
            Assert.Contains(timeoutIngest.RequestedMedia, item => item.ProviderMessageId == "staff-linked-file");
            Assert.DoesNotContain(timeoutIngest.RequestedMedia, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));
            staging.BlockExistsUntilCancelled = false;
        }

        staging.FailExistsOnCall = null;
        staging.ResetExistsCalls();
        var requested = (await WhatsAppStoreOf(database, staging, requestCursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Contains(requested, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));
        Assert.All(requested.Where(item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal)), item =>
            Assert.Equal(Convert.ToBase64String(Convert.FromHexString(memberFiles.Single(file => file.ProviderId == item.ProviderMessageId).Hash)), item.FileHash));
        Assert.Contains(requested, item => item.ProviderMessageId == "staff-linked-file");
        Assert.DoesNotContain(requested, item => item.ProviderMessageId == "recovery-00-01");
        Assert.Equal(
            At.AddMinutes(1),
            await database.ScalarAsync<DateTimeOffset>("SELECT MIN(LastAttemptedAtUtc) FROM WhatsAppBurstClaims"));

        // Worker deferrals move earlier claims to the back of its queue. That
        // shared timestamp must not make the reader repeat only another slice.
        var burstStore = StoreOf(database);
        foreach (var group in Enumerable.Range(0, 5))
        {
            await burstStore.DeferPendingClaimAsync(
                messageIds[$"recovery-{group:D2}-00"], At.AddMinutes(2), CancellationToken.None);
        }

        var afterWorkerDeferrals = (await WhatsAppStoreOf(database, staging, requestCursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Contains(afterWorkerDeferrals, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));
        Assert.Contains(afterWorkerDeferrals, item => item.ProviderMessageId == "staff-linked-file");

        staging.BlockExistsUntilCancelled = true;
        staging.ResetExistsCalls();
        var timedOut = (await WhatsAppStoreOf(database, staging, requestCursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Equal("staff-linked-file", Assert.Single(timedOut).ProviderMessageId);

        staging.BlockExistsUntilCancelled = false;
        staging.ResetExistsCalls();
        var recoveredAfterTimeout = (await WhatsAppStoreOf(database, staging, requestCursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Contains(recoveredAfterTimeout, item => item.ProviderMessageId.StartsWith("recovery-", StringComparison.Ordinal));

        staging.BlockExistsUntilCancelled = true;
        staging.ResetExistsCalls();
        using var callerCancellation = new CancellationTokenSource();
        await using (var scope = database.CreateAsyncScope())
        {
            var heartbeat = new RecordWhatsAppHeartbeat(
                WhatsAppStoreOf(database, staging, requestCursor),
                scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>(), new FixedTimeProvider(At));
            var canceledAnswer = heartbeat.ExecuteAsync("reader-cancel", RecoveryTestHealth(), callerCancellation.Token);
            try
            {
                var entered = await Task.WhenAny(staging.ExistsStarted, canceledAnswer)
                    .WaitAsync(TimeSpan.FromSeconds(30));
                if (entered == canceledAnswer)
                {
                    await canceledAnswer;
                    throw new InvalidOperationException("The heartbeat returned before the staging probe started.");
                }
                callerCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledAnswer);
            }
            finally
            {
                callerCancellation.Cancel();
            }
        }
    }

    [Fact]
    public async Task RecoveryCursorIsPerReaderAndIndependentOfWorkerDeferrals()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        var recoveryMessages = Enumerable.Range(0, 80)
            .Select(index => MakeRecoveryMessage(index))
            .ToArray();
        var linkedMessages = Enumerable.Range(0, 100)
            .Select(index => Image($"cursor-linked-{index:D2}", At.AddHours(1).AddSeconds(index)) with
            {
                FileHash = Convert.ToBase64String(SHA256.HashData([(byte)index, 0xA5])),
                IsMediaLocallyCached = true
            })
            .ToArray();
        await ApplyAsync(database, [.. recoveryMessages, .. linkedMessages]);

        var orderedRecovery = new List<(string ProviderId, Guid MessageId, string Key)>();
        await using (var context = await database.CreateContextAsync())
        {
            var providerIds = recoveryMessages.Select(item => item.ProviderMessageId).ToArray();
            var rows = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => providerIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal);
            var linkedProviderIds = linkedMessages.Select(item => item.ProviderMessageId).ToArray();
            var linkedRows = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => linkedProviderIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal);
            var chatId = await context.Set<WhatsAppChatEntity>().Where(item => item.ChatJid == ChatJid)
                .Select(item => item.Id).SingleAsync();
            foreach (var message in recoveryMessages)
            {
                var providerId = message.ProviderMessageId!;
                var row = rows[providerId];
                var firstMessageId = row.Id;
                var key = WhatsAppMediaKeys.KeyOf(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId))));
                var memberToken = WhatsAppBurstIntake.MemberToken(row.Id, 0);
                row.MediaBurstKey = memberToken;
                context.Add(new WhatsAppBurstClaimEntity
                {
                    FirstMessageId = firstMessageId,
                    ChatId = chatId,
                    SubmissionToken = WhatsAppBurstIntake.GroupToken(firstMessageId),
                    FirstTimestampUtc = At,
                    State = WhatsAppBurstClaimStates.Pending,
                    ClaimedAtUtc = At,
                    LastAttemptedAtUtc = At.AddMinutes(-1)
                });
                context.Add(new WhatsAppBurstClaimMemberEntity
                {
                    MessageId = row.Id,
                    FirstMessageId = firstMessageId,
                    Ordinal = 0,
                    MemberToken = memberToken,
                    TimestampUtc = At,
                    StagedBlobKey = key,
                    MimeType = "image/jpeg",
                    FileName = providerId + ".jpg"
                });
                orderedRecovery.Add((providerId, row.Id, key));
            }

            var principal = await SeededPrincipals.QdosAsync(context);
            var caseId = Guid.NewGuid();
            context.Add(new CaseEntity
            {
                Id = caseId, PrincipalId = principal.Id, SequenceLineageId = principal.SequenceLineageId,
                Year = 2031, Sequence = 93, Reference = "QDOS31093", Type = "inspection",
                InitialState = "NotReady", CustodyState = "confirmed", CreatedAtUtc = At,
                ConcurrencyToken = Guid.NewGuid()
            });
            context.AddRange(
                new CaseWorkflowEntity { CaseId = caseId, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
                new CaseDataSnapshotEntity
                {
                    WorkId = caseId, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = false, AcceptedAtUtc = At
                },
                new CaseMatchIndexEntity
                {
                    CaseId = caseId, PrincipalCode = "QDOS", MatchPolicyKey = "principal_case_match",
                    MatchPolicyVersion = 1, UpdatedAtUtc = At
                });
            foreach (var linked in linkedMessages)
            {
                context.Add(new WhatsAppMessageCaseLinkEntity
                {
                    Id = Guid.NewGuid(), MessageId = linkedRows[linked.ProviderMessageId!].Id, CaseId = caseId,
                    LinkedByActor = "test", LinkedAtUtc = At, LinkReason = "test", OperationKey = "cursor-link-" + linked.ProviderMessageId
                });
            }

            await context.SaveChangesAsync();
        }

        List<Guid> orderedIds;
        await using (var context = await database.CreateContextAsync())
        {
            orderedIds = await context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                .OrderBy(item => item.FirstMessageId).Select(item => item.FirstMessageId).ToListAsync();
        }
        orderedRecovery = orderedIds.Select(id => orderedRecovery.Single(item => item.MessageId == id)).ToList();
        var cursor = new WhatsAppMediaRequestCursor();
        var first = (await WhatsAppStoreOf(database, staging, cursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Equal(100, first.Count);
        Assert.Equal(50, first.Count(item => item.ProviderMessageId.StartsWith("cursor-recovery-", StringComparison.Ordinal)));
        Assert.Equal(50, first.Count(item => item.ProviderMessageId.StartsWith("cursor-linked-", StringComparison.Ordinal)));

        var burstStore = StoreOf(database);
        foreach (var item in orderedRecovery.Skip(50))
        {
            await burstStore.DeferPendingClaimAsync(item.MessageId, At, CancellationToken.None);
        }

        var next = (await WhatsAppStoreOf(database, staging, cursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Contains(next, item => item.ProviderMessageId == orderedRecovery[50].ProviderId);
        Assert.Contains(next, item => item.ProviderMessageId == orderedRecovery[79].ProviderId);
        var otherReader = (await WhatsAppStoreOf(database, staging, cursor)
            .GetInstructionsAsync("reader-2", CancellationToken.None)).RequestedMedia;
        Assert.Contains(otherReader, item => item.ProviderMessageId == orderedRecovery[0].ProviderId);
        Assert.Contains(otherReader, item => item.ProviderMessageId == orderedRecovery[49].ProviderId);

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppBurstClaimEntity>().ExecuteUpdateAsync(update => update
                .SetProperty(item => item.LastAttemptedAtUtc, (DateTimeOffset?)null));
        }
        var allLinked = (await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
            .GetInstructionsAsync("reader-linked-only", CancellationToken.None)).RequestedMedia;
        Assert.Equal(100, allLinked.Count);
        Assert.All(allLinked, item => Assert.StartsWith("cursor-linked-", item.ProviderMessageId, StringComparison.Ordinal));

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppBurstClaimEntity>().ExecuteUpdateAsync(update => update
                .SetProperty(item => item.LastAttemptedAtUtc, (DateTimeOffset?)At));
            var keptProviderIds = linkedMessages.Take(10).Select(item => item.ProviderMessageId).ToArray();
            var keptIds = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => keptProviderIds.Contains(item.ProviderMessageId)).Select(item => item.Id).ToArrayAsync();
            await context.Set<WhatsAppMessageCaseLinkEntity>()
                .Where(item => !keptIds.Contains(item.MessageId))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.UnlinkedAtUtc, (DateTimeOffset?)At)
                    .SetProperty(item => item.UnlinkedByActor, "test")
                    .SetProperty(item => item.UnlinkReason, "test"));
        }
        var borrowed = (await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
            .GetInstructionsAsync("reader-borrowed", CancellationToken.None)).RequestedMedia;
        Assert.Equal(90, borrowed.Count);
        Assert.Equal(10, borrowed.Count(item => item.ProviderMessageId.StartsWith("cursor-linked-", StringComparison.Ordinal)));
        Assert.Equal(80, borrowed.Count(item => item.ProviderMessageId.StartsWith("cursor-recovery-", StringComparison.Ordinal)));

        await using (var context = await database.CreateContextAsync())
        {
            var caseId = await context.Set<WhatsAppMessageCaseLinkEntity>()
                .Select(item => item.CaseId).FirstAsync();
            context.Add(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = orderedRecovery[0].MessageId, CaseId = caseId,
                LinkedByActor = "test", LinkedAtUtc = At, LinkReason = "test", OperationKey = "cursor-duplicate-link"
            });
            await context.SaveChangesAsync();
        }
        var duplicate = (await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
            .GetInstructionsAsync("reader-duplicate", CancellationToken.None)).RequestedMedia;
        Assert.Equal(90, duplicate.Count);
        Assert.Single(duplicate, item => item.ProviderMessageId == orderedRecovery[0].ProviderId);
        var newHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("new current file")));
        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == orderedRecovery[0].MessageId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.FileHash, newHash));
        }
        var differentHashes = (await WhatsAppStoreOf(database, staging, new WhatsAppMediaRequestCursor())
            .GetInstructionsAsync("reader-two-hashes", CancellationToken.None)).RequestedMedia;
        Assert.Equal(91, differentHashes.Count);
        Assert.Equal(2, differentHashes.Count(item => item.ProviderMessageId == orderedRecovery[0].ProviderId));
    }

    [Fact]
    public async Task RecoveryCursorResumesWithinItsProbeBudgetPage()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        var messages = Enumerable.Range(0, 101)
            .Select(index => MakeRecoveryMessage(1000 + index))
            .ToArray();
        await ApplyAsync(database, messages);
        var ids = new List<(string ProviderId, Guid MessageId, string Key)>();
        await using (var context = await database.CreateContextAsync())
        {
            var providerIds = messages.Select(item => item.ProviderMessageId).ToArray();
            var rows = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => providerIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal);
            var chatId = await context.Set<WhatsAppChatEntity>().Where(item => item.ChatJid == ChatJid)
                .Select(item => item.Id).SingleAsync();
            foreach (var message in messages)
            {
                var providerId = message.ProviderMessageId!;
                var row = rows[providerId];
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId)));
                var key = WhatsAppMediaKeys.KeyOf(hash);
                var token = WhatsAppBurstIntake.MemberToken(row.Id, 0);
                row.MediaBurstKey = token;
                context.Add(new WhatsAppBurstClaimEntity
                {
                    FirstMessageId = row.Id, ChatId = chatId, SubmissionToken = WhatsAppBurstIntake.GroupToken(row.Id),
                    FirstTimestampUtc = At, State = WhatsAppBurstClaimStates.Pending, ClaimedAtUtc = At,
                    LastAttemptedAtUtc = At
                });
                context.Add(new WhatsAppBurstClaimMemberEntity
                {
                    MessageId = row.Id, FirstMessageId = row.Id, Ordinal = 0, MemberToken = token,
                    TimestampUtc = At, StagedBlobKey = key, MimeType = "image/jpeg", FileName = providerId + ".jpg"
                });
                ids.Add((providerId, row.Id, key));
            }

            await context.SaveChangesAsync();
        }

        List<Guid> sqlOrder;
        await using (var context = await database.CreateContextAsync())
        {
            sqlOrder = await context.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
                .OrderBy(item => item.FirstMessageId).Select(item => item.FirstMessageId).ToListAsync();
        }
        ids = sqlOrder.Select(id => ids.Single(item => item.MessageId == id)).ToList();
        foreach (var item in ids.Take(100))
        {
            var digest = item.Key[WhatsAppMediaKeys.Prefix.Length..];
            await staging.StoreAsync(digest, SyntheticProbeBytes, "image/jpeg", CancellationToken.None);
        }

        var cursor = new WhatsAppMediaRequestCursor();
        var store = WhatsAppStoreOf(database, staging, cursor);
        Assert.Empty((await store.GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia);
        var nextPage = (await WhatsAppStoreOf(database, staging, cursor)
            .GetInstructionsAsync("reader-1", CancellationToken.None)).RequestedMedia;
        Assert.Contains(nextPage, item => item.ProviderMessageId == ids[100].ProviderId);
    }

    [Fact]
    public async Task RecoveryResumesInsideAClaimAndRequestsMissingMembers()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        var messages = Enumerable.Range(0, 102).Select(index => MakeRecoveryMessage(2000 + index)).ToArray();
        await ApplyAsync(database, messages);
        var groups = new List<List<(string ProviderId, string Key)>>();
        await using (var context = await database.CreateContextAsync())
        {
            var providerIds = messages.Select(item => item.ProviderMessageId).ToArray();
            var rows = await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => providerIds.Contains(item.ProviderMessageId))
                .OrderBy(item => item.Id).ToListAsync();
            var chatId = await context.Set<WhatsAppChatEntity>().Where(item => item.ChatJid == ChatJid)
                .Select(item => item.Id).SingleAsync();
            var firstRows = rows.Take(7).ToArray();
            var remaining = new Queue<RetainedWhatsAppMessageEntity>(rows.Skip(7));
            int[] groupSizes = [20, 20, 20, 20, 19, 2, 1];
            for (var group = 0; group < groupSizes.Length; group++)
            {
                var first = firstRows[group];
                context.Add(new WhatsAppBurstClaimEntity
                {
                    FirstMessageId = first.Id, ChatId = chatId,
                    SubmissionToken = WhatsAppBurstIntake.GroupToken(first.Id),
                    FirstTimestampUtc = At, State = WhatsAppBurstClaimStates.Pending,
                    ClaimedAtUtc = At, LastAttemptedAtUtc = At
                });
                var members = new List<(string ProviderId, string Key)>();
                for (var ordinal = 0; ordinal < groupSizes[group]; ordinal++)
                {
                    var row = ordinal == 0 ? first : remaining.Dequeue();
                    var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.ProviderMessageId)));
                    var key = WhatsAppMediaKeys.KeyOf(digest);
                    var token = WhatsAppBurstIntake.MemberToken(first.Id, ordinal);
                    row.MediaBurstKey = token;
                    context.Add(new WhatsAppBurstClaimMemberEntity
                    {
                        MessageId = row.Id, FirstMessageId = first.Id, Ordinal = ordinal,
                        MemberToken = token, TimestampUtc = At, StagedBlobKey = key,
                        MimeType = "image/jpeg", FileName = row.ProviderMessageId + ".jpg"
                    });
                    members.Add((row.ProviderMessageId, key));
                    if (group < 5 || group == 5 && ordinal == 0)
                    {
                        await staging.StoreAsync(digest, SyntheticProbeBytes, "image/jpeg", CancellationToken.None);
                    }
                }
                groups.Add(members);
            }
            await context.SaveChangesAsync();
        }

        var cursor = new WhatsAppMediaRequestCursor();
        var store = WhatsAppStoreOf(database, staging, cursor);
        Assert.Empty((await store.GetInstructionsAsync("reader-boundary", CancellationToken.None)).RequestedMedia);
        await staging.DeleteAsync(groups[5][0].Key, CancellationToken.None);
        var resumed = (await store.GetInstructionsAsync("reader-boundary", CancellationToken.None)).RequestedMedia;
        Assert.Single(resumed, item => item.ProviderMessageId == groups[5][1].ProviderId);
        Assert.DoesNotContain(resumed, item => item.ProviderMessageId == groups[5][0].ProviderId);
        Assert.Contains(resumed, item => item.ProviderMessageId == groups[6][0].ProviderId);
        var next = (await store.GetInstructionsAsync("reader-boundary", CancellationToken.None)).RequestedMedia;
        var following = (await store.GetInstructionsAsync("reader-boundary", CancellationToken.None)).RequestedMedia;
        Assert.Contains(next.Concat(following), item => item.ProviderMessageId == groups[5][0].ProviderId);
    }

    private static WhatsAppMessageInput MakeRecoveryMessage(int index)
    {
        var providerId = $"cursor-recovery-{index:D2}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providerId)));
        return Image(providerId, At.AddSeconds(index)) with
        {
            FileHash = Convert.ToBase64String(Convert.FromHexString(hash)),
            IsMediaLocallyCached = true
        };
    }

    private static WhatsAppHealthInput RecoveryTestHealth() =>
        new("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1);

    [Fact]
    public async Task CrashAfterFullCommitRecoversWithoutStagedBlobsAndRestagedMessagePreservesPendingClaimBlobOnPurge()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            await ApplyAtAsync(
                database,
                At.AddSeconds(20),
                Image("full-p", At.AddSeconds(10)),
                Image("full-q", At.AddSeconds(20)));
            await EnableChatMediaAsync(database);

            var staging = new InMemoryStaging();
            var keyP = await StageAsync(database, staging, "reader-1", "full-p", '7', 31, At.AddSeconds(10));
            var keyQ = await StageAsync(database, staging, "reader-1", "full-q", '8', 32, At.AddSeconds(20));

            await using (var scope = database.CreateAsyncScope())
            {
                var failAfterSubmit = new ThrowAfterGroupedSubmit(
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>());
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    failAfterSubmit,
                    new FixedTimeProvider(At.AddMinutes(10)));
                await Assert.ThrowsAsync<IOException>(() => settle.ExecuteAsync(10, CancellationToken.None));
            }

            // Even if both staged blobs are gone before retry, all members are already
            // durably committed so recovery completes the claim as Submitted without skipping.
            await staging.DeleteAsync(keyP, CancellationToken.None);
            await staging.DeleteAsync(keyQ, CancellationToken.None);
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddMinutes(15)));
                var summary = await settle.ExecuteAsync(10, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(2, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));
            Assert.Equal(
                1,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Submitted'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));

            // Cross-PR regression: a message is restaged to a new hash while its live Pending
            // claim still names the earlier blob key. Purging an expired message that shared
            // the earlier key must preserve that blob until the Pending claim completes.
            await ApplyAtAsync(database, At, Image("restaged-msg", At));
            var oldKey = await StageAsync(database, staging, "reader-1", "restaged-msg", 'E', 41, At);
            var chatId = await ChatIdAsync(database);
            var restagedId = await MessageIdAsync(database, "restaged-msg");
            var burstStore = StoreOf(database);
            var whatsAppStore = WhatsAppStoreOf(database);

            var claimed = await burstStore.ClaimAsync(
                new(
                    restagedId,
                    chatId,
                    WhatsAppBurstIntake.GroupToken(restagedId),
                    null,
                    At,
                    [new(restagedId, 0, WhatsAppBurstIntake.MemberToken(restagedId, 0), At, oldKey, "image/jpeg", "restaged.jpg")]),
                At.AddMinutes(2),
                CancellationToken.None);
            Assert.NotNull(claimed);

            // Restage the message row to a different hash while its Pending claim still names oldKey.
            var newKey = await StageAsync(database, staging, "reader-2", "restaged-msg", 'D', 42, At.AddMinutes(3));
            Assert.NotEqual(oldKey, newKey);

            // Purge an expired message that also referenced oldKey.
            await ApplyAtAsync(database, At.AddDays(-60), Image("expired-sharer", At.AddDays(-60)));
            await StageAsync(database, staging, "reader-1", "expired-sharer", 'E', 41, At.AddDays(-60));

            var purgeWhilePending = await whatsAppStore.PurgeExpiredAsync(At.AddDays(-30), 20, CancellationToken.None);
            Assert.Equal(1, purgeWhilePending.DeletedMessages);
            Assert.DoesNotContain(oldKey, purgeWhilePending.UnreferencedMediaKeys);

            // Once the claim completes, oldKey is no longer held by any pending claim.
            await burstStore.CompleteClaimAsync(restagedId, At.AddMinutes(5), await PendingClaimAsync(burstStore, restagedId), CancellationToken.None);
            await ApplyAtAsync(database, At.AddDays(-60), Image("expired-sharer-2", At.AddDays(-60)));
            await StageAsync(database, staging, "reader-1", "expired-sharer-2", 'E', 41, At.AddDays(-60));

            var purgeAfterComplete = await whatsAppStore.PurgeExpiredAsync(At.AddDays(-30), 20, CancellationToken.None);
            Assert.Equal(1, purgeAfterComplete.DeletedMessages);
            Assert.Contains(oldKey, purgeAfterComplete.UnreferencedMediaKeys);
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    [Fact]
    public async Task UnavailablePendingClaimsPageFairlySoFifthAndBeyondClaimsRecoverAtMinimumBudget()
    {
        var artifactRoot = CreateArtifactRoot();
        try
        {
            await using var database = await LocalDbTestDatabase.CreateAsync(
                localArtifactRootFactory: _ => artifactRoot);
            const int totalClaims = 26;
            var inputs = Enumerable.Range(1, totalClaims)
                .Select(i => Image($"fair-{i:D2}", At.AddMinutes(i * 5)))
                .ToArray();
            await ApplyAtAsync(database, At, inputs);
            await EnableChatMediaAsync(database);

            var chatId = await ChatIdAsync(database);
            var burstStore = StoreOf(database);
            var staging = new InMemoryStaging();
            var ids = new Guid[totalClaims];
            var keys = new string[totalClaims];
            for (var i = 0; i < totalClaims; i++)
            {
                var name = $"fair-{i + 1:D2}";
                ids[i] = await MessageIdAsync(database, name);
                var digest = (i + 1).ToString("X2", System.Globalization.CultureInfo.InvariantCulture) + new string('A', 62);
                byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)(i + 1)];
                keys[i] = await staging.StoreAsync(digest, content, "image/jpeg", CancellationToken.None);
                Assert.True(await WhatsAppStoreOf(database).RecordStagedMediaAsync(
                    "reader-1", name, keys[i], digest, content.Length, At, CancellationToken.None));

                var claimed = await burstStore.ClaimAsync(
                    new(
                        ids[i],
                        chatId,
                        WhatsAppBurstIntake.GroupToken(ids[i]),
                        null,
                        At.AddMinutes((i + 1) * 5),
                        [new(ids[i], 0, WhatsAppBurstIntake.MemberToken(ids[i], 0), At.AddMinutes((i + 1) * 5), keys[i], "image/jpeg", $"{name}.jpg")]),
                    At.AddHours(3).AddSeconds(i),
                    CancellationToken.None);
                Assert.NotNull(claimed);

                // Delete staged files for 1..4 and 6..25; keep 5 and 26 available.
                if (i != 4 && i != 25)
                {
                    await staging.DeleteAsync(keys[i], CancellationToken.None);
                }
            }

            // Pass 1 (maximumBursts = 1): pages past the 4 oldest unavailable claims and recovers #5.
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddHours(3).AddMinutes(30)));
                var summary = await settle.ExecuteAsync(1, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(1, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE FirstMessageId = '{ids[4]:D}' AND State = N'Submitted'"));
            Assert.Equal(
                25,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE State = N'Pending'"));

            // Pass 2 (maximumBursts = 1): scans bounded 20 unavailable claims (#6..#25) and stops.
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddHours(3).AddMinutes(31)));
                var summary = await settle.ExecuteAsync(1, CancellationToken.None);
                Assert.Equal(0, summary.Bursts);
                Assert.Equal(0, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            // Pass 3 (maximumBursts = 1): resumes via LastAttemptedAtUtc at #26 and recovers it.
            await using (var scope = database.CreateAsyncScope())
            {
                var settle = new SettleWhatsAppMediaBursts(
                    scope.ServiceProvider.GetRequiredService<IWhatsAppBurstStore>(),
                    staging,
                    scope.ServiceProvider.GetRequiredService<IGroupedIntakeSubmission>(),
                    new FixedTimeProvider(At.AddHours(3).AddMinutes(32)));
                var summary = await settle.ExecuteAsync(1, CancellationToken.None);
                Assert.Equal(1, summary.Bursts);
                Assert.Equal(1, summary.Images);
                Assert.Equal(0, summary.Skipped);
            }

            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM WhatsAppBurstClaims WHERE FirstMessageId = '{ids[25]:D}' AND State = N'Submitted'"));
            Assert.Equal(
                2,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM IntakeStagedReceipts WHERE SourceChannel = N'whatsapp'"));
            Assert.Equal(
                0,
                await database.ScalarAsync<int>("SELECT COUNT(*) FROM RetainedWhatsAppMessages WHERE MediaBurstKey = N'wa-skipped'"));
        }
        finally
        {
            DeleteDirectoryIfExists(artifactRoot);
        }
    }

    private static async Task AddReceiptAsync(LocalDbTestDatabase database, string channel, string token)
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
            SourceChannel = channel,
            ExternalReceiptToken = token,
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
    }

    private static Task<string> ProviderIdAsync(LocalDbTestDatabase database, Guid messageId) =>
        database.ScalarAsync<string>($"SELECT ProviderMessageId FROM RetainedWhatsAppMessages WHERE Id = '{messageId:D}'");

    private static async Task LinkAsync(
        LocalDbTestDatabase database,
        Guid caseId,
        string providerMessageId,
        bool ended = false,
        string? operationKey = null)
    {
        var messageId = await database.ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");
        await using var context = await database.CreateContextAsync();
        context.Add(new WhatsAppMessageCaseLinkEntity
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = caseId,
            LinkedByActor = "staff-1",
            LinkedAtUtc = At,
            LinkReason = "staff",
            OperationKey = operationKey ?? "key-" + providerMessageId,
            UnlinkedAtUtc = ended ? At.AddMinutes(5) : null,
            UnlinkedByActor = ended ? "staff-1" : null,
            UnlinkReason = ended ? "wrong Case" : null
        });
        await context.SaveChangesAsync();
    }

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

    private static async Task<string> NamesAsync(LocalDbTestDatabase database, WhatsAppBurst burst)
    {
        var ids = burst.Images.OrderBy(image => image.TimestampUtc).Select(image => image.MessageId).ToList();
        await using var context = await database.CreateContextAsync();
        var names = new List<string>();
        foreach (var id in ids)
        {
            names.Add(await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.Id == id)
                .Select(item => item.ProviderMessageId)
                .SingleAsync());
        }

        return string.Join(',', names);
    }

    private static async Task<WhatsAppBurstClaim> PendingClaimAsync(EfWhatsAppBurstStore store, Guid id) =>
        Assert.Single(await store.ListPendingClaimsAsync(100, null, CancellationToken.None), claim => claim.FirstMessageId == id);

    private static EfWhatsAppBurstStore StoreOf(
        LocalDbTestDatabase database, params IInterceptor[] interceptors) =>
        new(Factory(database, interceptors));

    private static PooledDbContextFactory<PegasusDbContext> Factory(
        LocalDbTestDatabase database, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<PegasusDbContext>()
            .UseSqlServer(database.ConnectionString)
            .AddInterceptors(interceptors)
            .Options);

    private static EfWhatsAppStore WhatsAppStoreOf(
        LocalDbTestDatabase database,
        IWhatsAppMediaStaging? staging = null,
        WhatsAppMediaRequestCursor? requestCursor = null) =>
        new(Factory(database), staging, requestCursor);

    private static Task<Guid> ChatIdAsync(LocalDbTestDatabase database) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM WhatsAppChats WHERE ChatJid = N'{ChatJid}'");

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static Task EnableChatMediaAsync(LocalDbTestDatabase database) =>
        database.ExecuteAsync("UPDATE WhatsAppChats SET AutoIngestImagesOverride = 1");

    private static async Task<string> StageAsync(
        LocalDbTestDatabase database,
        InMemoryStaging staging,
        string readerId,
        string providerMessageId,
        char hexDigit,
        byte tag,
        DateTimeOffset nowUtc)
    {
        var digest = new string(hexDigit, 64);
        byte[] content = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, tag];
        var key = await staging.StoreAsync(digest, content, "image/jpeg", CancellationToken.None);
        Assert.True(await WhatsAppStoreOf(database).RecordStagedMediaAsync(
            readerId,
            providerMessageId,
            key,
            digest,
            content.Length,
            nowUtc,
            CancellationToken.None));
        return key;
    }

    private static async Task<string> StageContentAsync(
        LocalDbTestDatabase database,
        InMemoryStaging staging,
        string readerId,
        string providerMessageId,
        byte[] content,
        DateTimeOffset nowUtc)
    {
        var digest = Convert.ToHexString(SHA256.HashData(content));
        var key = await staging.StoreAsync(digest, content, "image/jpeg", CancellationToken.None);
        Assert.True(await WhatsAppStoreOf(database).RecordStagedMediaAsync(
            readerId, providerMessageId, key, digest, content.Length, nowUtc, CancellationToken.None));
        return key;
    }

    private static string CreateArtifactRoot() =>
        Path.Combine(Path.GetTempPath(), "Pegasus.WhatsAppBurstPersistenceTests", Guid.NewGuid().ToString("N"));

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    /// <summary>The chat's files are wanted (its own override is on) and every image has a staged file.</summary>
    private static async Task ReadyAsync(LocalDbTestDatabase database, bool wanted)
    {
        await database.ExecuteAsync($"UPDATE WhatsAppChats SET AutoIngestImagesOverride = {(wanted ? 1 : 0)}");
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'd', 64) WHERE MimeType IS NOT NULL");
    }

    private static Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        ApplyAtAsync(database, At, messages);

    private static Task ApplyAtAsync(
        LocalDbTestDatabase database,
        DateTimeOffset retainedAt,
        params WhatsAppMessageInput[] messages) =>
        ApplyAsReaderAsync(database, "default", retainedAt, messages);

    private static async Task ApplyAsReaderAsync(
        LocalDbTestDatabase database,
        string readerId,
        DateTimeOffset retainedAt,
        params WhatsAppMessageInput[] messages) =>
        await WhatsAppStoreOf(database)
            .ApplyBatchAsync(readerId,
                new(
                    Guid.NewGuid(), false, retainedAt,
                    new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, retainedAt, 1),
                    null,
                    [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, retainedAt, 0, 0, null, false, false)],
                    null,
                    messages,
                    null,
                    null,
                    null),
                WhatsAppOwnNumbers.None,
                retainedAt,
                CancellationToken.None);

    private static WhatsAppMessageInput Image(string id, DateTimeOffset at) =>
        new(
            id, null, ChatJid, false, Author, null, null, at, "image", null, null, false, null, null, null,
            "image/jpeg", 1000, null, false, null, null, null, null, null, null, null, null, null);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class InMemoryStaging : IWhatsAppMediaStaging
    {
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        private int existsCalls;
        private TaskCompletionSource existsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int? FailExistsOnCall { get; set; }
        public bool AggregateFailure { get; set; }
        public bool BlockExistsUntilCancelled { get; set; }
        public Task ExistsStarted => existsStarted.Task;

        public void ResetExistsCalls()
        {
            existsCalls = 0;
            existsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task<string> StoreAsync(
            string sha256,
            ReadOnlyMemory<byte> content,
            string contentType,
            CancellationToken cancellationToken)
        {
            var key = WhatsAppMediaKeys.KeyOf(sha256);
            files.TryAdd(key, content.ToArray());
            return Task.FromResult(key);
        }

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            Task.FromResult(files.TryGetValue(storageKey, out var bytes) ? (ReadOnlyMemory<byte>?)bytes : null);

        public async Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref existsCalls) == FailExistsOnCall)
            {
                if (AggregateFailure)
                {
                    throw new AggregateException(new IOException("Synthetic staging probe failure."));
                }
                throw new IOException("Synthetic staging probe failure.");
            }

            if (BlockExistsUntilCancelled)
            {
                existsStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return files.ContainsKey(storageKey);
        }

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken)
        {
            files.Remove(storageKey);
            return Task.CompletedTask;
        }
    }

    private sealed class FailOnReceiveCallSubmission(IIntakeSubmission inner, int failOnCall) : IIntakeSubmission
    {
        private int calls;

        public Task<ReceivedIntake> ExecuteAsync(IntakeSource source, string operationKey, CancellationToken cancellationToken = default) =>
            inner.ExecuteAsync(source, operationKey, cancellationToken);

        public Task<ReceivedIntake> ExecuteStreamedAsync(StreamedIntakeSource source, string operationKey, CancellationToken cancellationToken = default) =>
            inner.ExecuteStreamedAsync(source, operationKey, cancellationToken);

        public Task<ReceivedIntake> ReceiveStreamedAsync(StreamedIntakeSource source, string operationKey, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref calls) == failOnCall)
            {
                throw new IOException("Simulated crash during grouped intake.");
            }

            return inner.ReceiveStreamedAsync(source, operationKey, cancellationToken);
        }

        public Task PublishCommittedAsync(ReceivedIntake received, CancellationToken cancellationToken = default) =>
            inner.PublishCommittedAsync(received, cancellationToken);
    }

    private sealed class ThrowAfterGroupedSubmit(IGroupedIntakeSubmission inner) : IGroupedIntakeSubmission
    {
        public async Task<GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
            StreamedGroupedIntakeSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            await inner.ExecuteStreamedAsync(request, cancellationToken);
            throw new IOException("Simulated crash after grouped publication.");
        }
    }
}
