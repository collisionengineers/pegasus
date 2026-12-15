using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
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
        Assert.Equal(["AB12CDE", "EF34GHI", "JK56LMN"], sets.Select(set => set.TypedRegistration!).ToArray());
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

    [Fact]
    public async Task ASetTheSenderTypedForKeepsItsRegistrationOnItsGroupAndOnlyStaffLinksMoveItToAnotherVehiclesCase()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ApplyAsync(
            database,
            Typed("typed-text", At.AddSeconds(-20), "EF34GHI"),
            Image("shot-0", At),
            Image("shot-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "shot-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "shot-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(bursts, staging, services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)));
        Assert.Equal(2, (await settle.ExecuteAsync(5, default)).Images);

        await using var db = await database.CreateContextAsync();
        var claim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("EF34GHI", claim.TypedRegistration);
        Assert.Null(claim.DeclaredCaseId);
        Assert.Equal("EF34GHI", await db.IntakeSubmissionGroups.Select(row => row.DeclaredRegistration).SingleAsync());

        var staged = await db.IntakeSubmissionGroupMembers.OrderBy(row => row.Ordinal)
            .Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }
        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, await bursts.LinkReceiptsAsync(10, default));

        // A link the system made to a Case that does not carry the typed
        // registration leaves the record where it is; staff confirming it moves it.
        await LinkAsync(database, target, "shot-0");
        await LinkAsync(database, target, "shot-1");
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
            .SetProperty(row => row.LinkReason, "quoted_reply"));
        var sweep = services.GetRequiredService<ILinkedWhatsAppBurstStore>();
        Assert.Empty(await sweep.ListLinkedBurstsAsync(5, default));

        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        Assert.Single(await sweep.ListLinkedBurstsAsync(5, default));
    }

    [Fact]
    public async Task ReleasingAMissingPictureOfATypedClaimKeepsItsTypedRegistration()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(
            database,
            Typed("typed-text", At.AddSeconds(-20), "AB12CDE"),
            Image("held", At),
            Image("missing", At.AddSeconds(5)));
        await EnableChatMediaAsync(database);
        var heldKey = await StageContentAsync(database, staging, "default", "held", [0xFF, 0xD8, 0xFF, 91], At);
        var missingKey = await StageContentAsync(database, staging, "default", "missing", [0xFF, 0xD8, 0xFF, 92], At);
        var held = await MessageIdAsync(database, "held");
        var missing = await MessageIdAsync(database, "missing");
        var chatId = await ChatIdAsync(database);
        var store = StoreOf(database);
        Assert.NotNull(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                held, chatId, WhatsAppBurstIntake.GroupToken(held), null, At,
                [
                    new(held, 0, WhatsAppBurstIntake.MemberToken(held, 0), At, heldKey, "image/jpeg", "held.jpg"),
                    new(missing, 1, WhatsAppBurstIntake.MemberToken(held, 1), At.AddSeconds(5), missingKey, "image/jpeg", "missing.jpg")
                ],
                TypedRegistration: "AB12CDE"),
            At.AddMinutes(1),
            CancellationToken.None));
        var claim = await PendingClaimAsync(store, held);

        var release = await store.ReleaseUnheldMembersAsync(claim, [missing], At.AddHours(2), CancellationToken.None);

        Assert.True(release.Released);
        Assert.Equal("AB12CDE", release.Remaining!.TypedRegistration);
        Assert.Equal("AB12CDE", (await PendingClaimAsync(store, held)).TypedRegistration);
    }

    [Fact]
    public async Task AStaffLinkEndedAfterListingStopsTheClaimThatDeclaredItsCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] bytes = [0xFF, 0xD8, 0xFF, 78];
        await ApplyAsync(database, Image("declared-pic", At));
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "default", "declared-pic", bytes, At);
        var other = await SeedCaseAsync(database, 72);
        await LinkAsync(database, other, "declared-pic");
        var messageId = await MessageIdAsync(database, "declared-pic");
        var store = StoreOf(database);
        var claim = new WhatsAppBurstClaim(
            messageId, await ChatIdAsync(database), WhatsAppBurstIntake.GroupToken(messageId), other, At,
            [new(messageId, 0, WhatsAppBurstIntake.MemberToken(messageId, 0), At, key, "image/jpeg", "declared.jpg")]);

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.UnlinkedAtUtc, At.AddMinutes(4))
                .SetProperty(row => row.UnlinkedByActor, "staff-1")
                .SetProperty(row => row.UnlinkReason, "wrong Case"));
        }

        Assert.Null(await store.ClaimAsync(claim, At.AddMinutes(5), CancellationToken.None));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppBurstClaims"));

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.UnlinkedAtUtc, (DateTimeOffset?)null)
                .SetProperty(row => row.UnlinkedByActor, (string?)null)
                .SetProperty(row => row.UnlinkReason, (string?)null));
        }

        var claimed = await store.ClaimAsync(claim, At.AddMinutes(6), CancellationToken.None);
        Assert.Equal(other, claimed!.DeclaredCaseId);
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
