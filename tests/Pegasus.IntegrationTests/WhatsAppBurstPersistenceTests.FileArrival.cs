using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task EqualTimestampPicturesCarryRowIdsAndAlbumInStableOrder()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database,
            Image("order-3", At) with { RowId = 3, ParentAlbumMessageKey = "album" },
            Image("order-1", At) with { RowId = 1, ParentAlbumMessageKey = "album" },
            Image("order-2", At) with { RowId = 2, ParentAlbumMessageKey = "album" });
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        foreach (var id in new[] { "order-3", "order-1", "order-2" })
            await StageContentAsync(database, staging, "reader-1", id, SyntheticProbeBytes, At);

        var burst = Assert.Single(await StoreOf(database).ListSettledAsync(At.AddMinutes(5), 10, CancellationToken.None));
        Assert.Collection(burst.Images,
            image => Assert.Equal(1L, image.RowId),
            image => Assert.Equal(2L, image.RowId),
            image => Assert.Equal(3L, image.RowId));
        Assert.All(burst.Images, image => Assert.Equal("album", image.AlbumKey));
        Assert.Equal("order-1,order-2,order-3", await NamesAsync(database, burst));
    }

    [Fact]
    public async Task ABacklogBurstWaitsForItsLastFileAndNinetySecondsOfQuiet()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstArrival = At.AddHours(3);
        await ApplyAtAsync(
            database,
            At,
            Image("backlog-arrived", At),
            Image("backlog-uploading", At.AddSeconds(5)) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "reader-1", "backlog-arrived", SyntheticProbeBytes, firstArrival);
        var store = StoreOf(database);

        // The first file's message is hours old, but its send's cached sibling still waits.
        Assert.Empty(await store.ListSettledAsync(firstArrival.AddSeconds(21), 10, CancellationToken.None));

        var lastArrival = firstArrival.AddSeconds(22);
        await StageContentAsync(database, staging, "reader-1", "backlog-uploading", SyntheticProbeBytes, lastArrival);
        Assert.Empty(await store.ListSettledAsync(lastArrival.AddSeconds(89), 10, CancellationToken.None));

        var settled = Assert.Single(await store.ListSettledAsync(lastArrival.AddSeconds(90), 10, CancellationToken.None));
        Assert.Equal(2, settled.Images.Count);
        Assert.Equal("backlog-arrived,backlog-uploading", await NamesAsync(database, settled));
    }

    [Fact]
    public async Task AFileUploadPauseLongerThanNinetySecondsStartsQuietAgainWhenTheNextFileArrives()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstArrival = At.AddHours(3);
        await ApplyAtAsync(
            database,
            At,
            Image("paused-first", At),
            Image("paused-last", At.AddSeconds(5)) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "reader-1", "paused-first", SyntheticProbeBytes, firstArrival);
        var store = StoreOf(database);

        // The first file has been quiet for over 90 seconds, but the send still has a cached file pending.
        Assert.Empty(await store.ListSettledAsync(firstArrival.AddSeconds(91), 10, CancellationToken.None));

        var lastArrival = firstArrival.AddSeconds(95);
        await StageContentAsync(database, staging, "reader-1", "paused-last", SyntheticProbeBytes, lastArrival);
        Assert.Empty(await store.ListSettledAsync(lastArrival.AddSeconds(89), 10, CancellationToken.None));

        var settled = Assert.Single(await store.ListSettledAsync(lastArrival.AddSeconds(90), 10, CancellationToken.None));
        Assert.Equal("paused-first,paused-last", await NamesAsync(database, settled));
    }

    [Fact]
    public async Task AStagedBurstDoesNotWaitForAnUnstagedFileInAnotherBurstOfItsSend()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstArrival = At.AddHours(3);
        await ApplyAtAsync(
            database,
            At,
            Typed("first-vehicle", At.AddSeconds(-20), "AB12CDE"),
            Typed("second-vehicle", At.AddSeconds(80), "EF34GHI"),
            Image("ready-first-burst", At),
            Image("pending-second-burst", At.AddSeconds(100)) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "reader-1", "ready-first-burst", SyntheticProbeBytes, firstArrival);
        var store = StoreOf(database);

        var settled = Assert.Single(await store.ListSettledAsync(firstArrival.AddSeconds(90), 10, CancellationToken.None));

        Assert.Equal("AB12CDE", settled.TypedRegistration);
        Assert.Equal("ready-first-burst", await NamesAsync(database, settled));
    }

    [Fact]
    public async Task ACachedFileThatNeverArrivesStopsHoldingItsSendAnHourAfterTheFirstArrival()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var firstArrival = At.AddHours(3);
        await ApplyAtAsync(
            database,
            firstArrival,
            Image("expired-first", At),
            Image("expired-missing", At.AddSeconds(5)) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "reader-1", "expired-first", SyntheticProbeBytes, firstArrival);
        var store = StoreOf(database);

        Assert.Empty(await store.ListSettledAsync(
            firstArrival.Add(WhatsAppBurstIntake.FileWait).AddSeconds(-1), 10, CancellationToken.None));

        var settled = Assert.Single(await store.ListSettledAsync(
            firstArrival.Add(WhatsAppBurstIntake.FileWait), 10, CancellationToken.None));
        Assert.Equal("expired-first", await NamesAsync(database, settled));
    }

    [Fact]
    public async Task AnOldCachedFileInAQuietChatIsExcludedByTheSqlListing()
    {
        var counter = new SqlStatementCounter();
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var oldAt = At.AddHours(-3);
        await ApplyAtAsync(database, oldAt, Image("quiet-old-cached", oldAt) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);
        var store = StoreOf(database, counter);

        Assert.Empty(await store.ListSettledAsync(At, 10, CancellationToken.None));

        var candidateQuery = Assert.Single(counter.Reads, read =>
            read.CommandText.Contains("[RetainedWhatsAppMessages]", StringComparison.Ordinal)
            && read.CommandText.Contains("[PreClaimPlateBlobKey]", StringComparison.Ordinal));
        Assert.Equal(0, candidateQuery.Rows);
    }

    [Fact]
    public async Task ASetWithoutFileArrivalObservationsKeepsTodaysNinetySecondMessageClock()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(database, Image("no-arrival-first", At), Image("no-arrival-last", At.AddSeconds(10)));
        await ReadyAsync(database, wanted: true);
        var store = StoreOf(database);

        Assert.Empty(await store.ListSettledAsync(At.AddSeconds(99), 10, CancellationToken.None));

        var settled = Assert.Single(await store.ListSettledAsync(At.AddSeconds(100), 10, CancellationToken.None));
        Assert.Equal("no-arrival-first,no-arrival-last", await NamesAsync(database, settled));
    }
}
