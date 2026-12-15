using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task APlateReadKeptOnAMessageComesBackWithItsPictureOnlyWhileTheFileIsTheSame()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] bytes = [0xFF, 0xD8, 0xFF, 61];
        await ApplyAsync(database, Image("read-0", At), Image("read-1", At.AddSeconds(5)));
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "default", "read-0", bytes, At);
        await StageContentAsync(database, staging, "default", "read-1", bytes, At);
        var first = await MessageIdAsync(database, "read-0");
        var second = await MessageIdAsync(database, "read-1");
        var read = PlateRead(key, bytes, "AB12CDE");
        var store = StoreOf(database);

        Assert.True(await store.RecordPlateReadAsync(first, read, CancellationToken.None));
        // Another pass reading the same bytes loses: the first read stands.
        var late = PlateRead(key, bytes, "EF34GHI") with
        {
            Outcome = VrmRecognitionOutcomeKind.TechnicalFailure,
            Registration = null,
            Confidence = null
        };
        Assert.False(await store.RecordPlateReadAsync(first, late, CancellationToken.None));

        var burst = Assert.Single(await store.ListSettledAsync(At.AddMinutes(5), 10, CancellationToken.None));
        Assert.Equal(read, burst.Images.Single(image => image.MessageId == first).PlateRead);
        Assert.Null(burst.Images.Single(image => image.MessageId == second).PlateRead);

        await database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET StagedBlobKey = N'whatsapp-staging/' + REPLICATE(N'F', 64) WHERE ProviderMessageId = N'read-0'");
        burst = Assert.Single(await store.ListSettledAsync(At.AddMinutes(5), 10, CancellationToken.None));
        Assert.Null(burst.Images.Single(image => image.MessageId == first).PlateRead);
    }

    [Fact]
    public async Task AClaimedPicturesStoredReadIsFoundByItsMemberTokenAndFileHashAndNoLongerChanges()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        byte[] bytes = [0xFF, 0xD8, 0xFF, 62];
        await ApplyAsync(database, Image("found-0", At));
        await EnableChatMediaAsync(database);
        var key = await StageContentAsync(database, staging, "default", "found-0", bytes, At);
        var messageId = await MessageIdAsync(database, "found-0");
        var read = PlateRead(key, bytes, "AB12CDE");
        var store = StoreOf(database);
        Assert.True(await store.RecordPlateReadAsync(messageId, read, CancellationToken.None));
        var token = WhatsAppBurstIntake.MemberToken(messageId, 0);
        Assert.NotNull(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                messageId, await ChatIdAsync(database), WhatsAppBurstIntake.GroupToken(messageId), null, At,
                [new(messageId, 0, token, At, key, "image/jpeg", "found.jpg")]),
            At.AddMinutes(1),
            CancellationToken.None));
        var finder = new EfWhatsAppPlateReads(Factory(database));

        Assert.Equal(read, await finder.FindAsync(token, read.Sha256.ToLowerInvariant(), CancellationToken.None));
        Assert.Null(await finder.FindAsync(token, new string('A', 64), CancellationToken.None));
        Assert.Null(await finder.FindAsync("wa-unknown", read.Sha256, CancellationToken.None));

        // A claimed picture's read is frozen with it.
        Assert.False(await store.RecordPlateReadAsync(messageId, PlateRead(key, bytes, "EF34GHI"), CancellationToken.None));
        Assert.Equal(read, await finder.FindAsync(token, read.Sha256, CancellationToken.None));
    }

    [Fact]
    public async Task ARunOfTwoVehiclesIsCutByItsPlatesAndTheGroupsKeepThoseReadsWithoutReadingAgain()
    {
        var engine = new CountingTwoPlates();
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: engine);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        await ApplyAsync(database, Image("cut-0", At), Image("cut-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "cut-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "cut-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        var settle = new SettleWhatsAppMediaBursts(
            services.GetRequiredService<IWhatsAppBurstStore>(),
            staging,
            services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)),
            engine);

        var summary = await settle.ExecuteAsync(5, CancellationToken.None);

        // One listed burst, cut into two sets by its plates.
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(2, summary.Images);
        Assert.Equal(2, engine.Calls);
        await using var db = await database.CreateContextAsync();
        Assert.Equal(2, await db.IntakeSubmissionGroups.CountAsync());
        var staged = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }

        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, engine.Calls);
        Assert.Equal(
            ["AB12CDE", "SB12RHK"],
            (await db.ImageVrmSuggestions.Select(row => row.SuggestedRegistration!).ToArrayAsync()).Order().ToArray());
    }

    [Fact]
    public async Task ASystemLinkOnEveryPictureDoesNotFileTheRunSoItsPlatesStillCutItAndTheSweepLeavesIt()
    {
        var engine = new CountingTwoPlates();
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: engine);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ApplyAsync(database, Image("linked-0", At), Image("linked-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "linked-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "linked-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        await LinkAsync(database, target, "linked-0");
        await LinkAsync(database, target, "linked-1");
        await using var db = await database.CreateContextAsync();
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
            .SetProperty(row => row.LinkReason, "quoted_reply"));
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(
            bursts,
            staging,
            services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)),
            engine);

        Assert.Equal(2, (await settle.ExecuteAsync(5, CancellationToken.None)).Images);

        var claims = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().ToListAsync();
        Assert.Equal(2, claims.Count);
        Assert.All(claims, claim => Assert.Null(claim.DeclaredCaseId));
        var staged = await db.IntakeSubmissionGroupMembers.Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }

        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, await bursts.LinkReceiptsAsync(10, CancellationToken.None));
        Assert.Empty(await services.GetRequiredService<ILinkedWhatsAppBurstStore>().ListLinkedBurstsAsync(5, CancellationToken.None));
    }

    private static WhatsAppStoredPlateRead PlateRead(string key, byte[] bytes, string plate) =>
        new(key, Convert.ToHexString(SHA256.HashData(bytes)), VrmRecognitionOutcomeKind.Suggested, plate, 0.95,
            "engine", "1", "hash", null, null);

    private sealed class CountingTwoPlates : IVrmRecognitionEngine
    {
        public int Calls { get; private set; }

        public Task<VrmRecognitionResult> RecognizeAsync(ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken)
        {
            Calls++;
            return new FakeVrmRecognitionEngine(imageBytes.Span.SequenceEqual(MultiFormatFixture.Photograph(1)) ? "SB12RHK" : "AB12CDE")
                .RecognizeAsync(imageBytes, cancellationToken);
        }
    }
}
