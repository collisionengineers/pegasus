using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task ElevenSevenAndElevenPicturesTypedForThreeVehiclesAreListedAsThreeSets()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var messages = new List<WhatsAppMessageInput>();
        (string Registration, int Start, int Count)[] vehicles =
            [("AB12CDE", 0, 11), ("EF34GHI", 600, 7), ("JK56LMN", 1200, 11)];
        foreach (var (registration, start, count) in vehicles)
        {
            messages.Add(Typed($"text-{registration}", At.AddSeconds(start - 30), registration));
            messages.AddRange(Enumerable.Range(0, count)
                .Select(index => Image($"pic-{registration}-{index}", At.AddSeconds(start + (10 * index)))));
        }

        await ApplyAsync(database, [.. messages]);
        await ReadyAsync(database, wanted: true);

        var sets = await StoreOf(database).ListSettledAsync(At.AddMinutes(40), 10, CancellationToken.None);

        Assert.Equal([11, 7, 11], sets.Select(set => set.Images.Count).ToArray());
        Assert.Equal(["AB12CDE", "EF34GHI", "JK56LMN"], sets.Select(set => set.TypedRegistration).ToArray());
    }

    [Fact]
    public async Task AStaffLinkAddedAfterListingStopsTheClaimAndTheTypedRegistrationIsKeptOnTheClaim()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] bytes = [0xFF, 0xD8, 0xFF, 77];
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var fileHash = Convert.ToBase64String(Convert.FromHexString(digest));
        await ApplyAsync(
            database,
            Typed("typed-text", At.AddSeconds(-20), "AB12CDE"),
            Image("typed-pic", At) with { FileHash = fileHash });
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "reader-1", "typed-pic", bytes, At);
        var other = await SeedCaseAsync(database, 71);
        var store = StoreOf(database);
        var listed = Assert.Single(await store.ListSettledAsync(At.AddMinutes(5), 10, CancellationToken.None));
        Assert.Equal("AB12CDE", listed.TypedRegistration);
        var messageId = listed.FirstMessageId;
        var claim = new WhatsAppBurstClaim(
            messageId, listed.ChatId, WhatsAppBurstIntake.GroupToken(messageId), null, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, key, "image/jpeg", "typed.jpg")],
            TypedRegistration: "AB12CDE");

        await LinkAsync(database, other, "typed-pic");
        Assert.Null(await store.ClaimAsync(claim, At.AddMinutes(5), CancellationToken.None));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.UnlinkedAtUtc, At.AddMinutes(4))
                .SetProperty(row => row.UnlinkedByActor, "staff-1")
                .SetProperty(row => row.UnlinkReason, "wrong Case"));
        }

        Assert.NotNull(await store.ClaimAsync(claim, At.AddMinutes(6), CancellationToken.None));
        var pending = await PendingClaimAsync(store, messageId);
        Assert.Equal("AB12CDE", pending.TypedRegistration);
        Assert.Null(pending.DeclaredCaseId);
    }

    private static WhatsAppMessageInput Typed(string id, DateTimeOffset at, string text) =>
        Image(id, at) with
        {
            MessageType = "chat",
            Body = text,
            MimeType = null,
            FileSize = null
        };
}
