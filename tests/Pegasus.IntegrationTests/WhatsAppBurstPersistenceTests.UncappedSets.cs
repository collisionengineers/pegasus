using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task AReadSmallerThanASetStillListsTheWholeSetOnceItsEndIsReached()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        // Eight pictures five seconds apart: the first read of three ends inside the set.
        await ApplyAsync(
            database,
            [.. Enumerable.Range(0, 8).Select(index => Image($"paged-{index}", At.AddSeconds(5 * index)))]);
        await ReadyAsync(database, wanted: true);
        var store = new EfWhatsAppBurstStore(Factory(database)) { PageSize = 3 };

        var set = Assert.Single(await store.ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));

        Assert.Equal(8, set.Images.Count);
        Assert.Equal(set.Images.OrderBy(image => image.TimestampUtc).Select(image => image.MessageId), set.Images.Select(image => image.MessageId));
    }

    [Fact]
    public async Task PicturesAtOneMomentAreNeitherLostNorRepeatedAcrossReads()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            [.. Enumerable.Range(0, 5).Select(index => Image($"tied-{index}", At))]);
        await ReadyAsync(database, wanted: true);
        var store = new EfWhatsAppBurstStore(Factory(database)) { PageSize = 2 };

        var set = Assert.Single(await store.ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));

        Assert.Equal(5, set.Images.Select(image => image.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task ListingNeverStallsHoweverManyPicturesShareOneMoment()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            [.. Enumerable.Range(0, 25).Select(index => Image($"moment-{index:00}", At))]);
        await ReadyAsync(database, wanted: true);
        var store = new EfWhatsAppBurstStore(Factory(database)) { PageSize = 1 };

        var set = Assert.Single(await store.ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));

        Assert.Equal(25, set.Images.Count);
    }

    [Fact]
    public async Task AnAlbumAndATypedRunThatReachPastAReadAreStillOneSetEach()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            Image("album-0", At) with { ParentAlbumMessageKey = "alb" },
            Image("album-1", At.AddSeconds(100)) with { ParentAlbumMessageKey = "alb" },
            Image("album-2", At.AddSeconds(110)) with { ParentAlbumMessageKey = "alb" },
            Typed("typed-text-0", At.AddHours(1).AddSeconds(-30), "AB12CDE"),
            Image("typed-0", At.AddHours(1)),
            Typed("typed-text-1", At.AddHours(1).AddSeconds(570), "AB12CDE"),
            Image("typed-1", At.AddHours(1).AddSeconds(600)));
        await ReadyAsync(database, wanted: true);
        var store = new EfWhatsAppBurstStore(Factory(database)) { PageSize = 2 };

        var sets = await store.ListSettledAsync(At.AddHours(3), 10, CancellationToken.None);

        Assert.Equal([3, 2], sets.Select(set => set.Images.Count).ToArray());
        Assert.Equal("AB12CDE", sets[1].TypedRegistration);
    }

    [Fact]
    public async Task EveryPartOfABurstIsClaimedInOneStepOrNoneIs()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("part-a", At), Image("part-b", At.AddSeconds(5)), Image("part-c", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var keyA = await StageContentAsync(database, staging, "default", "part-a", [0xFF, 0xD8, 0xFF, 96], At);
        var keyB = await StageContentAsync(database, staging, "default", "part-b", [0xFF, 0xD8, 0xFF, 97], At);
        var keyC = await StageContentAsync(database, staging, "default", "part-c", [0xFF, 0xD8, 0xFF, 98], At);
        var a = await MessageIdAsync(database, "part-a");
        var b = await MessageIdAsync(database, "part-b");
        var c = await MessageIdAsync(database, "part-c");
        var chatId = await ChatIdAsync(database);
        var store = StoreOf(database);
        WhatsAppBurstClaim Part(Guid first, string key, params (Guid Id, string Key)[] more) =>
            new(
                first, chatId, WhatsAppBurstIntake.GroupToken(first), null, At,
                [
                    new(first, 0, WhatsAppBurstIntake.MemberToken(first, 0), At, key, "image/jpeg", "a.jpg"),
                    .. more.Select((member, index) => new WhatsAppBurstClaimMember(
                        member.Id, index + 1, WhatsAppBurstIntake.MemberToken(first, index + 1), At, member.Key, "image/jpeg", "m.jpg"))
                ])
            {
                InheritedPlateRegistration = "AB12CDE"
            };

        // The last picture was restaged since the burst was listed: the whole burst waits.
        Assert.Null(await store.ClaimAllAsync(
            [Part(a, keyA), Part(b, keyB, (c, "whatsapp-staging/" + new string('E', 64)))],
            At.AddMinutes(1),
            CancellationToken.None));
        Assert.Empty(await store.ListPendingClaimsAsync(100, null, CancellationToken.None));
        await using (var context = await database.CreateContextAsync())
        {
            Assert.Equal(0, await context.Set<RetainedWhatsAppMessageEntity>().CountAsync(message => message.MediaBurstKey != null));
        }

        var claimed = await store.ClaimAllAsync(
            [Part(a, keyA), Part(b, keyB, (c, keyC))], At.AddMinutes(2), CancellationToken.None);

        Assert.Equal([1, 2], claimed!.Select(claim => claim.Members.Count).ToArray());
        var pending = await store.ListPendingClaimsAsync(100, null, CancellationToken.None);
        Assert.Equal(2, pending.Count);
        Assert.All(pending, claim => Assert.Equal("AB12CDE", claim.InheritedPlateRegistration));
    }

    [Fact]
    public async Task ASetOfTwentyFivePicturesIsListedAsOneSet()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAsync(
            database,
            [.. Enumerable.Range(0, 25).Select(index => Image($"many-{index:00}", At.AddSeconds(index)))]);
        await ReadyAsync(database, wanted: true);

        var set = Assert.Single(await StoreOf(database).ListSettledAsync(At.AddMinutes(10), 10, CancellationToken.None));

        Assert.Equal(25, set.Images.Count);
    }

    [Fact]
    public async Task APlateInheritedFromABytecutRunIsKeptOnItsClaimAndSurvivesAReleaseAndIsReadByTheGroup()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("held", At), Image("missing", At.AddSeconds(5)), Image("typed", At.AddMinutes(30)));
        await EnableChatMediaAsync(database);
        var heldKey = await StageContentAsync(database, staging, "default", "held", [0xFF, 0xD8, 0xFF, 93], At);
        var missingKey = await StageContentAsync(database, staging, "default", "missing", [0xFF, 0xD8, 0xFF, 94], At);
        var typedKey = await StageContentAsync(database, staging, "default", "typed", [0xFF, 0xD8, 0xFF, 95], At.AddMinutes(30));
        var held = await MessageIdAsync(database, "held");
        var missing = await MessageIdAsync(database, "missing");
        var typed = await MessageIdAsync(database, "typed");
        var chatId = await ChatIdAsync(database);
        var store = StoreOf(database);
        Assert.NotNull(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                held, chatId, WhatsAppBurstIntake.GroupToken(held), null, At,
                [
                    new(held, 0, WhatsAppBurstIntake.MemberToken(held, 0), At, heldKey, "image/jpeg", "held.jpg"),
                    new(missing, 1, WhatsAppBurstIntake.MemberToken(held, 1), At.AddSeconds(5), missingKey, "image/jpeg", "missing.jpg")
                ])
            {
                InheritedPlateRegistration = "AB12CDE"
            },
            At.AddMinutes(1),
            CancellationToken.None));
        Assert.NotNull(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                typed, chatId, WhatsAppBurstIntake.GroupToken(typed), null, At.AddMinutes(30),
                [new(typed, 0, WhatsAppBurstIntake.MemberToken(typed, 0), At.AddMinutes(30), typedKey, "image/jpeg", "typed.jpg")],
                TypedRegistration: "EF34GHI")
            {
                InheritedPlateRegistration = "AB12CDE"
            },
            At.AddMinutes(31),
            CancellationToken.None));
        var reads = new EfImageIntakeSourceReads(Factory(database));

        Assert.Equal("AB12CDE", (await PendingClaimAsync(store, held)).InheritedPlateRegistration);
        Assert.Equal("AB12CDE", (await reads.ReadSplitRunAsync(WhatsAppBurstIntake.GroupToken(held), CancellationToken.None))!.InheritedPlate);
        // A claim that names its vehicle another way never inherits one.
        Assert.Null(await reads.ReadSplitRunAsync(WhatsAppBurstIntake.GroupToken(typed), CancellationToken.None));

        var release = await store.ReleaseUnheldMembersAsync(
            await PendingClaimAsync(store, held), [missing], At.AddHours(2), CancellationToken.None);

        Assert.True(release.Released);
        Assert.Equal("AB12CDE", release.Remaining!.InheritedPlateRegistration);
        Assert.Equal("AB12CDE", (await PendingClaimAsync(store, held)).InheritedPlateRegistration);
        Assert.Equal("AB12CDE", (await reads.ReadSplitRunAsync(WhatsAppBurstIntake.GroupToken(held), CancellationToken.None))!.InheritedPlate);
    }

    [Fact]
    public async Task AnUnresolvedRunsFlagIsKeptOnItsClaimSurvivesAReleaseAndIsReadForTheGroup()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("flag-held", At), Image("flag-missing", At.AddSeconds(5)));
        await EnableChatMediaAsync(database);
        var heldKey = await StageContentAsync(database, staging, "default", "flag-held", [0xFF, 0xD8, 0xFF, 99], At);
        var missingKey = await StageContentAsync(database, staging, "default", "flag-missing", [0xFF, 0xD8, 0xFF, 100], At);
        var held = await MessageIdAsync(database, "flag-held");
        var missing = await MessageIdAsync(database, "flag-missing");
        var store = StoreOf(database);
        Assert.NotNull(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                held, await ChatIdAsync(database), WhatsAppBurstIntake.GroupToken(held), null, At,
                [
                    new(held, 0, WhatsAppBurstIntake.MemberToken(held, 0), At, heldKey, "image/jpeg", "held.jpg"),
                    new(missing, 1, WhatsAppBurstIntake.MemberToken(held, 1), At.AddSeconds(5), missingKey, "image/jpeg", "missing.jpg")
                ])
            {
                RunUnresolved = true
            },
            At.AddMinutes(1),
            CancellationToken.None));
        var reads = new EfImageIntakeSourceReads(Factory(database));
        var token = WhatsAppBurstIntake.GroupToken(held);

        Assert.True((await PendingClaimAsync(store, held)).RunUnresolved);
        Assert.True((await reads.ReadSplitRunAsync(token, CancellationToken.None))!.Unresolved);

        var release = await store.ReleaseUnheldMembersAsync(
            await PendingClaimAsync(store, held), [missing], At.AddHours(2), CancellationToken.None);

        Assert.True(release.Released);
        Assert.True(release.Remaining!.RunUnresolved);
        Assert.True((await reads.ReadSplitRunAsync(token, CancellationToken.None))!.Unresolved);
    }
}
