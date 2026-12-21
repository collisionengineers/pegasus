using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

public sealed partial class WhatsAppBurstPersistenceTests
{
    [Fact]
    public async Task ASizeCutPartReadsTheStoredPlateResultsOfItsWholeRun()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("run-first", At), Image("run-second", At.AddSeconds(1)));
        await EnableChatMediaAsync(database);
        byte[] firstBytes = [0xFF, 0xD8, 0xFF, 71];
        byte[] secondBytes = [0xFF, 0xD8, 0xFF, 72];
        var firstKey = await StageContentAsync(database, staging, "default", "run-first", firstBytes, At);
        var secondKey = await StageContentAsync(database, staging, "default", "run-second", secondBytes, At.AddSeconds(1));
        var first = await MessageIdAsync(database, "run-first");
        var second = await MessageIdAsync(database, "run-second");
        var chat = await ChatIdAsync(database);
        var store = StoreOf(database);
        Assert.True(await store.RecordPlateReadAsync(first, PlateRead(firstKey, firstBytes, "AB12CDE"), default));
        Assert.True(await store.RecordPlateReadAsync(second, PlateRead(secondKey, secondBytes, "EF34GHI"), default));
        WhatsAppBurstClaim Part(Guid id, string key) => new(id, chat, WhatsAppBurstIntake.GroupToken(id), null, At,
            [new(id, 0, WhatsAppBurstIntake.MemberToken(id, 0), At, key, "image/jpeg", "fixture.jpg")]) { RunKey = first };
        Assert.NotNull(await store.ClaimAllAsync([Part(first, firstKey), Part(second, secondKey)], At.AddMinutes(1), default));

        var run = await new EfImageIntakeSourceReads(Factory(database)).ReadSplitRunAsync(WhatsAppBurstIntake.GroupToken(first), default);
        Assert.NotNull(run);
        Assert.Collection(run!.RunRecognitions!.Select(item => item.NormalizedRegistration).OrderBy(item => item),
            item => Assert.Equal("AB12CDE", item),
            item => Assert.Equal("EF34GHI", item));

        await using (var context = await database.CreateContextAsync())
        {
            var removed = await context.Set<RetainedWhatsAppMessageEntity>().SingleAsync(item => item.Id == second);
            removed.RevokedAtUtc = At.AddMinutes(2);
            await context.SaveChangesAsync();
        }
        run = await new EfImageIntakeSourceReads(Factory(database)).ReadSplitRunAsync(WhatsAppBurstIntake.GroupToken(first), default);
        Assert.Equal("AB12CDE", Assert.Single(run!.RunRecognitions!).NormalizedRegistration);
    }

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
                RunUnresolved = true,
                RunKey = held
            },
            At.AddMinutes(1),
            CancellationToken.None));
        var reads = new EfImageIntakeSourceReads(Factory(database));
        var token = WhatsAppBurstIntake.GroupToken(held);

        Assert.True((await PendingClaimAsync(store, held)).RunUnresolved);
        Assert.Equal(held, (await PendingClaimAsync(store, held)).RunKey);
        Assert.True((await reads.ReadSplitRunAsync(token, CancellationToken.None))!.Unresolved);

        var release = await store.ReleaseUnheldMembersAsync(
            await PendingClaimAsync(store, held), [missing], At.AddHours(2), CancellationToken.None);

        Assert.True(release.Released);
        Assert.True(release.Remaining!.RunUnresolved);
        Assert.Equal(held, release.Remaining.RunKey);
        Assert.True((await reads.ReadSplitRunAsync(token, CancellationToken.None))!.Unresolved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePartsOfARunCutBySizeAreJudgedAsTheWholeRunWhateverLinksTouchOnePart(bool everyPictureLinked)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("run-a", At), Image("run-b", At.AddSeconds(5)), Image("run-c", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var keys = new[]
        {
            await StageContentAsync(database, staging, "default", "run-a", [0xFF, 0xD8, 0xFF, 101], At),
            await StageContentAsync(database, staging, "default", "run-b", [0xFF, 0xD8, 0xFF, 102], At),
            await StageContentAsync(database, staging, "default", "run-c", [0xFF, 0xD8, 0xFF, 103], At)
        };
        var ids = new[]
        {
            await MessageIdAsync(database, "run-a"),
            await MessageIdAsync(database, "run-b"),
            await MessageIdAsync(database, "run-c")
        };
        var target = await SeedCaseAsync(database, 75);
        string[] linkedProviders = everyPictureLinked ? ["run-a", "run-b", "run-c"] : ["run-c"];
        foreach (var provider in linkedProviders)
        {
            await LinkAsync(database, target, provider);
        }

        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LinkedByActor, "staff-1")
                .SetProperty(row => row.LinkReason, "staff"));
        }

        var chatId = await ChatIdAsync(database);
        WhatsAppBurstClaim Part(int from, int count) =>
            new(
                ids[from], chatId, WhatsAppBurstIntake.GroupToken(ids[from]), null, At,
                [.. Enumerable.Range(0, count).Select(index => new WhatsAppBurstClaimMember(
                    ids[from + index], index, WhatsAppBurstIntake.MemberToken(ids[from], index), At, keys[from + index], "image/jpeg", "m.jpg"))])
            {
                RunKey = ids[0]
            };

        var claimed = await StoreOf(database).ClaimAllAsync([Part(0, 2), Part(2, 1)], At.AddMinutes(1), CancellationToken.None);

        // A link on only the last picture declares no Case for it; a link on the whole run would have.
        if (everyPictureLinked)
        {
            Assert.Null(claimed);
        }
        else
        {
            Assert.All(claimed!, claim => Assert.Null(claim.DeclaredCaseId));
        }
    }

    [Fact]
    public async Task APartOfARunCutBySizeIsFiledByALateLinkOnlyWhenItStandsOnEverySurvivingPictureOfTheRun()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var target = await CreateDestinationAsync(services, "MJ68WFB");
        await ApplyAsync(database, Image("late-0", At), Image("late-1", At.AddSeconds(10)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "late-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "late-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(bursts, staging, services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)));
        Assert.Equal(2, (await settle.ExecuteAsync(5, default)).Images);
        await using var db = await database.CreateContextAsync();
        var staged = await db.IntakeSubmissionGroupMembers.OrderBy(row => row.Ordinal)
            .Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }

        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(2, await bursts.LinkReceiptsAsync(10, default));
        await LinkAsync(database, target, "late-0");
        await LinkAsync(database, target, "late-1");
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        var sweep = services.GetRequiredService<ILinkedWhatsAppBurstStore>();

        // The claim becomes one part of a run whose other part holds a picture nobody linked:
        // its own pictures are linked, the run is not.
        var claim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync();
        await ApplyAsync(database, Image("late-2", At.AddSeconds(20)));
        var sibling = await MessageIdAsync(database, "late-2");
        await db.Set<WhatsAppBurstClaimEntity>().ExecuteUpdateAsync(set => set.SetProperty(row => row.RunKey, claim.FirstMessageId));
        db.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
        {
            FirstMessageId = sibling,
            ChatId = claim.ChatId,
            SubmissionToken = "sibling-part",
            State = WhatsAppBurstClaimStates.Submitted,
            FirstTimestampUtc = At.AddSeconds(20),
            ClaimedAtUtc = At.AddMinutes(1),
            RunKey = claim.FirstMessageId
        });
        db.Set<WhatsAppBurstClaimMemberEntity>().Add(new WhatsAppBurstClaimMemberEntity
        {
            MessageId = sibling,
            FirstMessageId = sibling,
            Ordinal = 0,
            MemberToken = "sibling-member",
            TimestampUtc = At.AddSeconds(20),
            StagedBlobKey = "sibling-key",
            MimeType = "image/jpeg",
            FileName = "late-2.jpg"
        });
        await db.SaveChangesAsync();
        Assert.Empty(await sweep.ListLinkedBurstsAsync(5, default));

        await LinkAsync(database, target, "late-2");
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        Assert.Equal(target, Assert.Single(await sweep.ListLinkedBurstsAsync(5, default)).CaseId);

        // Another Case linked to the part's own pictures but not to the whole run
        // does not compete; one linked to every picture of the run does.
        var other = await CreateDestinationAsync(services, "EF34GHI");
        await LinkAsync(database, other, "late-0");
        await LinkAsync(database, other, "late-1");
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        Assert.Equal(target, Assert.Single(await sweep.ListLinkedBurstsAsync(5, default)).CaseId);

        await LinkAsync(database, other, "late-2");
        await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
            .SetProperty(row => row.LinkedByActor, "staff-1")
            .SetProperty(row => row.LinkReason, "staff"));
        Assert.Empty(await sweep.ListLinkedBurstsAsync(5, default));
    }

    [Fact]
    public async Task ARunCutBySizeIsListedByTheLateSweepForTheCaseTheSameRunUncutWouldGet()
    {
        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        var caseX = await CreateDestinationAsync(services, "MJ68WFB");
        var caseY = await CreateDestinationAsync(services, "EF34GHI");
        string[] providers = ["par-0", "par-1", "par-2"];
        await ApplyAsync(database, Image("par-0", At), Image("par-1", At.AddSeconds(10)), Image("par-2", At.AddSeconds(20)));
        await EnableChatMediaAsync(database);
        var staging = new InMemoryStaging();
        await StageContentAsync(database, staging, "default", "par-0", MultiFormatFixture.Photograph(1), At);
        await StageContentAsync(database, staging, "default", "par-1", MultiFormatFixture.Photograph(2), At.AddSeconds(10));
        await StageContentAsync(database, staging, "default", "par-2", MultiFormatFixture.Photograph(3), At.AddSeconds(20));
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var settle = new SettleWhatsAppMediaBursts(bursts, staging, services.GetRequiredService<IGroupedIntakeSubmission>(),
            new FixedTimeProvider(At.AddMinutes(10)));
        Assert.Equal(3, (await settle.ExecuteAsync(5, default)).Images);
        await using var db = await database.CreateContextAsync();
        var staged = await db.IntakeSubmissionGroupMembers.OrderBy(row => row.Ordinal)
            .Select(row => row.StagedReceiptId).ToArrayAsync();
        foreach (var id in staged)
        {
            await IntakeWebDriver.DrainStagedAsync(services, id);
        }

        await IntakeWebDriver.ReconcileGroupedImageIntakeAsync(services);
        Assert.Equal(3, await bursts.LinkReceiptsAsync(10, default));

        var claim = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync();
        var messages = new[] { await MessageIdAsync(database, "par-0"), await MessageIdAsync(database, "par-1"), await MessageIdAsync(database, "par-2") };
        await ApplyAsync(database, Image("par-key", At.AddSeconds(30)));
        var siblingKey = await MessageIdAsync(database, "par-key");
        db.Set<WhatsAppBurstClaimEntity>().Add(new WhatsAppBurstClaimEntity
        {
            FirstMessageId = siblingKey,
            ChatId = claim.ChatId,
            SubmissionToken = "sibling-part",
            State = WhatsAppBurstClaimStates.Submitted,
            FirstTimestampUtc = At.AddSeconds(30),
            ClaimedAtUtc = At.AddMinutes(1)
        });
        await db.SaveChangesAsync();
        var sweep = services.GetRequiredService<ILinkedWhatsAppBurstStore>();

        Guid[] CasesOf(string pattern, int picture)
        {
            var last = picture == 2;
            return pattern switch
            {
                "someX" => picture < 2 ? [caseX] : [],
                "lastOnlyX" => last ? [caseX] : [],
                "allX" or "allXBySystem" => [caseX],
                "allXAndLastY" or "allXByStaffAndLastYBySystem" => last ? [caseX, caseY] : [caseX],
                "allXAndFirstTwoY" => last ? [caseX] : [caseX, caseY],
                "allXAndAllY" => [caseX, caseY],
                _ => []
            };
        }

        async Task<Guid[]> ListedAsync(string pattern, string layout)
        {
            await db.Set<WhatsAppMessageCaseLinkEntity>().ExecuteDeleteAsync();
            for (var picture = 0; picture < providers.Length; picture++)
            {
                foreach (var caseId in CasesOf(pattern, picture))
                {
                    await LinkAsync(database, caseId, providers[picture]);
                }
            }

            Guid? bySystem = pattern switch { "allXBySystem" => caseX, "allXByStaffAndLastYBySystem" => caseY, _ => null };
            if (bySystem is { } systemCase)
            {
                var changed = await db.Set<WhatsAppMessageCaseLinkEntity>().Where(row => row.CaseId == systemCase).ExecuteUpdateAsync(set => set
                    .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                    .SetProperty(row => row.LinkReason, "quoted_reply"));
                Assert.Equal(pattern == "allXBySystem" ? 3 : 1, changed);
            }

            // "whole": all three pictures on the listed claim. "head": the listed
            // claim keeps the first two and the third is another part of the run.
            // "last": the listed claim keeps only the third.
            var runKey = layout == "whole" ? (Guid?)null : claim.FirstMessageId;
            await db.Set<WhatsAppBurstClaimEntity>().ExecuteUpdateAsync(set => set.SetProperty(row => row.RunKey, runKey));
            Guid[] away = layout switch { "head" => [messages[2]], "last" => [messages[0], messages[1]], _ => [] };
            await db.Set<WhatsAppBurstClaimMemberEntity>().Where(row => away.Contains(row.MessageId))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.FirstMessageId, siblingKey));
            await db.Set<WhatsAppBurstClaimMemberEntity>().Where(row => !away.Contains(row.MessageId) && messages.Contains(row.MessageId))
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.FirstMessageId, claim.FirstMessageId));
            await db.Set<WhatsAppBurstClaimEntity>().Where(row => row.FirstMessageId == siblingKey)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.RunKey, runKey));
            return [.. (await sweep.ListLinkedBurstsAsync(5, default)).Select(item => item.CaseId).OrderBy(id => id)];
        }

        var filedAnywhere = false;
        foreach (var pattern in new[]
        {
            "none", "someX", "lastOnlyX", "allX", "allXAndLastY", "allXAndFirstTwoY", "allXAndAllY",
            "allXBySystem", "allXByStaffAndLastYBySystem"
        })
        {
            var uncut = await ListedAsync(pattern, "whole");
            filedAnywhere |= uncut.Length > 0;
            if (pattern is "allX" or "allXAndLastY" or "allXAndFirstTwoY" or "allXByStaffAndLastYBySystem")
            {
                Guid[] expected = [caseX];
                Assert.Equal(expected, uncut);
            }

            var head = await ListedAsync(pattern, "head");
            Assert.True(uncut.SequenceEqual(head), $"{pattern}: cut (head) differs from uncut");
            var last = await ListedAsync(pattern, "last");
            Assert.True(uncut.SequenceEqual(last), $"{pattern}: cut (last) differs from uncut");
        }

        Assert.True(filedAnywhere);
    }
}
