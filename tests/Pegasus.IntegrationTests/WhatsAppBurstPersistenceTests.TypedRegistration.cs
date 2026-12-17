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
    public async Task TheFourteenDecemberRunsAreClaimedAsThreeSetsAndOnlyTheMiddleRegistersTheCasesRegistration()
    {
        var firstPictureAt = new DateTimeOffset(2031, 5, 6, 19, 5, 15, TimeSpan.Zero);
        var firstPassAt = firstPictureAt.AddSeconds(45);
        const string middleCaseRegistration = "EF34GHI";
        (string Registration, string Vehicle, int Start, int Count)[] vehicles =
        [
            ("AB12CDE", "a", 0, 11),
            ("EF34GHI", "b", 22, 7),
            ("JK56LMN", "c", 93, 11)
        ];
        var messages = new List<WhatsAppMessageInput>();
        var pictureNumber = 0;
        foreach (var (registration, vehicle, start, count) in vehicles)
        {
            for (var index = 0; index < count; index++)
            {
                var seconds = start + ((index * 2) / (count - 1));
                messages.Add(Image($"pic-{vehicle}-{index}", firstPictureAt.AddSeconds(seconds)));
            }

            messages.Add(Typed($"text-{vehicle}", firstPictureAt.AddSeconds(start + 2), registration));
        }

        using var host = new IntakeWebApplicationFactory("Development", true, recognitionEngine: new FakeVrmRecognitionEngine());
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        await CreateDestinationAsync(services, middleCaseRegistration);
        var staging = new InMemoryStaging();
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var submission = services.GetRequiredService<IGroupedIntakeSubmission>();
        var applied = 0;
        var summaries = new List<WhatsAppBurstSummary>();
        for (var minute = 0; minute < 4; minute++)
        {
            var passAt = firstPassAt.AddMinutes(minute);
            var arriving = new List<WhatsAppMessageInput>();
            while (applied < messages.Count && messages[applied].TimestampUtc <= passAt)
            {
                arriving.Add(messages[applied++]);
            }

            if (arriving.Count > 0)
            {
                await ApplyAtAsync(database, passAt, [.. arriving]);
                await EnableChatMediaAsync(database);
                foreach (var picture in arriving.Where(message => message.MimeType is not null))
                {
                    await StageContentAsync(
                        database,
                        staging,
                        "default",
                        picture.ProviderMessageId!,
                        MultiFormatFixture.Photograph((byte)++pictureNumber),
                        passAt);
                }
            }

            var settle = new SettleWhatsAppMediaBursts(bursts, staging, submission, new FixedTimeProvider(passAt));
            summaries.Add(await settle.ExecuteAsync(10, CancellationToken.None));
        }

        Assert.Equal(messages.Count, applied);
        Assert.Collection(
            summaries,
            // One send with no pause over two minutes: its last files arrive at
            // the second pass, and all three sets wait 90 seconds from then.
            summary => Assert.Equal(0, summary.Bursts),
            summary => Assert.Equal(0, summary.Bursts),
            summary => Assert.Equal(0, summary.Bursts),
            summary => Assert.Equal(3, summary.Bursts));
        await using var db = await database.CreateContextAsync();
        var claims = await db.Set<WhatsAppBurstClaimEntity>().AsNoTracking()
            .OrderBy(claim => claim.FirstTimestampUtc)
            .ToListAsync();
        Assert.Equal(3, claims.Count);
        Assert.Collection(
            claims,
            claim => Assert.Equal("AB12CDE", claim.TypedRegistration),
            claim => Assert.Equal(middleCaseRegistration, claim.TypedRegistration),
            claim => Assert.Equal("JK56LMN", claim.TypedRegistration));

        var claimMembers = await db.Set<WhatsAppBurstClaimMemberEntity>().AsNoTracking().ToListAsync();
        var providerIds = await db.Set<RetainedWhatsAppMessageEntity>().AsNoTracking()
            .ToDictionaryAsync(message => message.Id, message => message.ProviderMessageId);
        var groups = await db.IntakeSubmissionGroups.AsNoTracking()
            .Where(group => group.SourceChannel == "whatsapp")
            .ToListAsync();
        Assert.Equal(3, groups.Count);
        foreach (var claim in claims)
        {
            var group = Assert.Single(groups, item => string.Equals(
                item.SubmissionToken, claim.SubmissionToken, StringComparison.Ordinal));
            Assert.Equal(claim.TypedRegistration, group.DeclaredRegistration);

            var memberIds = claimMembers.Where(member => member.FirstMessageId == claim.FirstMessageId)
                .OrderBy(member => member.Ordinal)
                .Select(member => member.MessageId)
                .ToArray();
            var expectedCount = claim.TypedRegistration switch
            {
                "AB12CDE" => 11,
                "EF34GHI" => 7,
                "JK56LMN" => 11,
                _ => 0
            };
            Assert.Equal(expectedCount, memberIds.Length);
            var memberProviderIds = memberIds.Select(id => providerIds[id]!).ToArray();
            Assert.All(memberProviderIds, id => Assert.StartsWith("pic-", id, StringComparison.Ordinal));
            var run = memberProviderIds[0].Split('-')[1];
            Assert.All(memberProviderIds, id => Assert.StartsWith($"pic-{run}-", id, StringComparison.Ordinal));
            if (claim.TypedRegistration == middleCaseRegistration)
            {
                Assert.Equal(middleCaseRegistration, group.DeclaredRegistration);
            }
            else
            {
                Assert.NotEqual(middleCaseRegistration, group.DeclaredRegistration);
            }
        }
    }

    [Fact]
    public async Task ABacklogSendInTheReplayWaitsForItsLastUploadAndThenForQuiet()
    {
        var sentAt = At.AddHours(-3);
        var firstArrival = At;
        using var host = new IntakeWebApplicationFactory("Development", true);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = await host.DatabaseAsync;
        await ApplyAtAsync(
            database,
            sentAt,
            Typed("replay-registration", sentAt.AddSeconds(-20), "AB12CDE"),
            Image("replay-first", sentAt),
            Image("replay-last", sentAt.AddSeconds(5)) with { IsMediaLocallyCached = true });
        await EnableChatMediaAsync(database);

        var staging = new InMemoryStaging();
        var bursts = services.GetRequiredService<IWhatsAppBurstStore>();
        var submission = services.GetRequiredService<IGroupedIntakeSubmission>();
        await StageContentAsync(
            database, staging, "default", "replay-first", MultiFormatFixture.Photograph(1), firstArrival);
        var beforeLastUpload = new SettleWhatsAppMediaBursts(
            bursts, staging, submission, new FixedTimeProvider(firstArrival.AddSeconds(21)));
        Assert.Equal(0, (await beforeLastUpload.ExecuteAsync(10, CancellationToken.None)).Bursts);

        var lastArrival = firstArrival.AddSeconds(22);
        await StageContentAsync(
            database, staging, "default", "replay-last", MultiFormatFixture.Photograph(2), lastArrival);
        var beforeQuietEnds = new SettleWhatsAppMediaBursts(
            bursts, staging, submission, new FixedTimeProvider(lastArrival.AddSeconds(89)));
        Assert.Equal(0, (await beforeQuietEnds.ExecuteAsync(10, CancellationToken.None)).Bursts);

        var afterQuiet = new SettleWhatsAppMediaBursts(
            bursts, staging, submission, new FixedTimeProvider(lastArrival.AddSeconds(90)));
        var summary = await afterQuiet.ExecuteAsync(10, CancellationToken.None);
        Assert.Equal(1, summary.Bursts);
        Assert.Equal(2, summary.Images);
        await using var context = await database.CreateContextAsync();
        var claim = await context.Set<WhatsAppBurstClaimEntity>().AsNoTracking().SingleAsync();
        Assert.Equal("AB12CDE", claim.TypedRegistration);
        Assert.Equal(2, await context.Set<WhatsAppBurstClaimMemberEntity>().CountAsync());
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

    [Fact]
    public async Task ASystemLinkedCaseCarryingTheTypedRegistrationDeclaresTheSetWhileAnotherLinkedCaseDoesNotBlockIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var staging = new InMemoryStaging();
        await ApplyAsync(database, Image("two-links", At), Image("one-link", At.AddMinutes(30)));
        await EnableChatMediaAsync(database);
        var twoKey = await StageContentAsync(database, staging, "default", "two-links", [0xFF, 0xD8, 0xFF, 81], At);
        var oneKey = await StageContentAsync(database, staging, "default", "one-link", [0xFF, 0xD8, 0xFF, 82], At);
        var wrong = await SeedCaseAsync(database, 73);
        var right = await SeedCaseAsync(database, 74);
        await IndexAsync(database, wrong, "AB12CDE");
        await IndexAsync(database, right, "EF34GHI");
        await LinkAsync(database, wrong, "two-links", operationKey: "two-wrong");
        await LinkAsync(database, right, "two-links", operationKey: "two-right");
        await LinkAsync(database, right, "one-link");
        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<WhatsAppMessageCaseLinkEntity>().ExecuteUpdateAsync(set => set
                .SetProperty(row => row.LinkedByActor, WhatsAppCaseAssociationPolicy.SystemActorId)
                .SetProperty(row => row.LinkReason, "quoted_reply"));
        }

        var chat = await ChatIdAsync(database);
        var store = StoreOf(database);
        var two = await MessageIdAsync(database, "two-links");
        var one = await MessageIdAsync(database, "one-link");

        // Linked to two Cases, only one of which carries the typed registration.
        var claimed = await store.ClaimAsync(
            new WhatsAppBurstClaim(
                two, chat, WhatsAppBurstIntake.GroupToken(two), right, At,
                [new(two, 0, WhatsAppBurstIntake.MemberToken(two, 0), At, twoKey, "image/jpeg", "two.jpg")])
            {
                TypedInput = "EF34GHI"
            },
            At.AddMinutes(1),
            CancellationToken.None);
        Assert.Equal(right, claimed!.DeclaredCaseId);

        // The Case's registration changed since the set was listed: it no longer declares.
        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<CaseMatchIndexEntity>().Where(row => row.CaseId == right)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.NormalizedVrm, "XX99XXX"));
        }

        Assert.Null(await store.ClaimAsync(
            new WhatsAppBurstClaim(
                one, chat, WhatsAppBurstIntake.GroupToken(one), right, At.AddMinutes(30),
                [new(one, 0, WhatsAppBurstIntake.MemberToken(one, 0), At.AddMinutes(30), oneKey, "image/jpeg", "one.jpg")])
            {
                TypedInput = "EF34GHI"
            },
            At.AddMinutes(31),
            CancellationToken.None));
    }

    private static async Task IndexAsync(LocalDbTestDatabase database, Guid caseId, string registration)
    {
        await using var context = await database.CreateContextAsync();
        context.Add(new CaseMatchIndexEntity
        {
            CaseId = caseId,
            PrincipalCode = "QDOS",
            NormalizedVrm = registration,
            MatchPolicyKey = "principal_case_match",
            MatchPolicyVersion = 1,
            UpdatedAtUtc = At
        });
        await context.SaveChangesAsync();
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
