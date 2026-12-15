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
        Assert.Equal("AB12CDE", await reads.ReadInheritedPlateAsync(WhatsAppBurstIntake.GroupToken(held), CancellationToken.None));
        // A claim that names its vehicle another way never inherits one.
        Assert.Null(await reads.ReadInheritedPlateAsync(WhatsAppBurstIntake.GroupToken(typed), CancellationToken.None));

        var release = await store.ReleaseUnheldMembersAsync(
            await PendingClaimAsync(store, held), [missing], At.AddHours(2), CancellationToken.None);

        Assert.True(release.Released);
        Assert.Equal("AB12CDE", release.Remaining!.InheritedPlateRegistration);
        Assert.Equal("AB12CDE", (await PendingClaimAsync(store, held)).InheritedPlateRegistration);
        Assert.Equal("AB12CDE", await reads.ReadInheritedPlateAsync(WhatsAppBurstIntake.GroupToken(held), CancellationToken.None));
    }
}
