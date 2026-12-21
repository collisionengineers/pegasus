using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Which Case a WhatsApp message is linked to by the sweep and by staff,
/// against a real database: the signals, a link staff ended staying ended,
/// and the history each link leaves on its Case.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppCaseAssociationPersistenceTests
{
    private const string ChatJid = "447700900200@s.whatsapp.net";
    private const string HiddenChatJid = "447700900201@s.whatsapp.net";

    private static readonly string[] EligibleLinkNames =
    [
        "ok", "same", "elsewhere", "decided", "revoked", "ended", "standing", "stale", "hidden", "oncase"
    ];

    private static readonly string[] HeldNames = ["m-1", "m-2", "m-3"];
    private const string Author = "447700900200@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Fact]
    public async Task AMessageNamingOneOpenCasesRegistrationIsLinkedOnceWithItsHistoryAndOthersAreLeftAlone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 1, registration: "AB12 CDE");
        await ApplyAsync(
            database,
            Message("m-plate", At, "Hi, the car is AB12 CDE, thanks"),
            Message("m-chatter", At.AddMinutes(10), "no plate here"),
            Message("m-revoked", At.AddMinutes(20), "AB12 CDE") with { RevokedAtUtc = At.AddMinutes(21) });
        var sweep = SweepOf(database);

        Assert.Equal(new WhatsAppAssociationSummary(2, 1), await sweep.ExecuteAsync(100, CancellationToken.None));
        Assert.Equal(new WhatsAppAssociationSummary(1, 0), await sweep.ExecuteAsync(100, CancellationToken.None));

        var link = Assert.Single(await LinksOfAsync(database, "m-plate"));
        Assert.Equal(caseId, link.CaseId);
        Assert.Equal("whatsapp-association", link.LinkedByActor);
        Assert.Equal("vehicle_registration", link.LinkReason);
        Assert.Equal(WhatsAppCaseAssociationPolicy.PolicyKey, link.PolicyKey);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'case' AND AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_message_linked' AND PolicyVersion = N'whatsapp-case-association/v5'"));
    }

    [Fact]
    public async Task ACaseTwoCasesShareWaitsUntilAReferenceNamesOneOfThem()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var first = await SeedCaseAsync(database, 11, registration: "XY34 ZZZ");
        await SeedCaseAsync(database, 12, registration: "XY34 ZZZ", claimToken: "CLAIM-48450");
        await ApplyAsync(
            database,
            Message("m-shared", At, "it is XY34 ZZZ"),
            Message("m-reference", At.AddMinutes(10), "QDOS31011 is XY34 ZZZ"),
            Message("m-claim", At.AddMinutes(20), "ref CLAIM-48450, plate XY34 ZZZ"));

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Empty(await LinksOfAsync(database, "m-shared"));
        var byReference = Assert.Single(await LinksOfAsync(database, "m-reference"));
        Assert.Equal(first, byReference.CaseId);
        Assert.Equal("case_or_claim_reference,vehicle_registration", byReference.LinkReason);
        var byClaim = Assert.Single(await LinksOfAsync(database, "m-claim"));
        Assert.NotEqual(first, byClaim.CaseId);
    }

    [Fact]
    public async Task AQuotedReplyFollowsTheLinkedMessageButSharingItsAlbumOrSenderDoesNot()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 21, registration: "CD56 EFG");
        await ApplyAsync(
            database,
            Message("m-1", At, "CD56 EFG") with { AuthorJid = Author },
            Message("m-burst", At.AddSeconds(20), null) with { AuthorJid = Author, MessageType = "image" },
            Message("m-late", At.AddSeconds(200), null) with { AuthorJid = Author, MessageType = "image" },
            Message("m-reply", At.AddMinutes(10), "yes please") with { QuotedStanzaId = "m-1", AuthorJid = "other@s.whatsapp.net" },
            Message("m-album-1", At.AddMinutes(60), "CD56 EFG") with { ParentAlbumMessageKey = "ALB1", AuthorJid = Author },
            Message("m-album-2", At.AddMinutes(90), null) with { ParentAlbumMessageKey = "ALB1", AuthorJid = "other@s.whatsapp.net", MessageType = "image" });

        var summary = await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Equal(new WhatsAppAssociationSummary(6, 3), summary);
        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "m-reply")).LinkReason);
        Assert.Equal("vehicle_registration", Assert.Single(await LinksOfAsync(database, "m-1")).LinkReason);
        Assert.Equal("vehicle_registration", Assert.Single(await LinksOfAsync(database, "m-album-1")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "m-burst"));
        Assert.Empty(await LinksOfAsync(database, "m-album-2"));
        Assert.Empty(await LinksOfAsync(database, "m-late"));
        await using var reading = await database.CreateContextAsync();
        Assert.All(
            await reading.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking().ToListAsync(),
            item => Assert.Equal(caseId, item.CaseId));
    }

    [Fact]
    public async Task ThreeVehiclesFromOneSenderLinkOnlyTheMiddleTextWhenOnlyItsRegistrationHasACase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var middle = await SeedCaseAsync(database, 1, registration: "AB12 CDE");
        var messages = new List<WhatsAppMessageInput>();

        // Each run lasts two seconds. The next run starts 20 and then
        // 69 seconds after the previous run's final photograph.
        AddRun("first", 0, 11, "XY34 ZZZ");
        AddRun("middle", 22, 7, "AB12 CDE");
        AddRun("third", 93, 11, "CD56 EFG");
        await ApplyAsync(database, [.. messages]);

        var sweep = SweepOf(database);
        Assert.Equal(new WhatsAppAssociationSummary(32, 1), await sweep.ExecuteAsync(100, default));
        // On a second pass all the earlier pictures can see the standing link.
        Assert.Equal(new WhatsAppAssociationSummary(31, 0), await sweep.ExecuteAsync(100, default));
        await using var db = await database.CreateContextAsync();
        var link = await db.Set<WhatsAppMessageCaseLinkEntity>().SingleAsync();
        Assert.Equal(await MessageIdAsync(database, "middle-text"), link.MessageId);
        Assert.Equal(middle, link.CaseId);
        Assert.Equal("vehicle_registration", link.LinkReason);

        void AddRun(string name, int start, int pictures, string registration)
        {
            for (var i = 0; i < pictures; i++)
            {
                var sent = At.AddSeconds(start + 2 * i / (pictures - 1));
                messages.Add(Message($"{name}-{i}", sent, null) with
                {
                    AuthorJid = Author, MessageType = "image", MimeType = "image/jpeg"
                });
            }
            messages.Add(Message($"{name}-text", At.AddSeconds(start + 3), registration) with { AuthorJid = Author });
        }
    }

    [Fact]
    public async Task AReplyQuotesTheBareStanzaIdOfAMessageStoredUnderItsFullKey()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 41, registration: "MN12 OPQ");
        var plain = "false_" + ChatJid + "_3EB0AAA";
        var withAuthor = "false_120363043077428456@g.us_3EB0CCC_" + Author;
        await ApplyAsync(
            database,
            Message(plain, At, "MN12 OPQ"),
            Message(withAuthor, At.AddMinutes(5), "MN12 OPQ"),
            Message("r-plain", At.AddMinutes(10), "yes") with { QuotedStanzaId = "3EB0AAA", AuthorJid = "other@s.whatsapp.net" },
            Message("r-author", At.AddMinutes(20), "yes") with { QuotedStanzaId = "3EB0CCC", AuthorJid = "other@s.whatsapp.net" },
            Message("r-partial", At.AddMinutes(30), "yes") with { QuotedStanzaId = "3EB0", AuthorJid = "other@s.whatsapp.net" });

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "r-plain")).LinkReason);
        Assert.Equal("quoted_reply", Assert.Single(await LinksOfAsync(database, "r-author")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "r-partial"));
        Assert.Equal(caseId, Assert.Single(await LinksOfAsync(database, "r-plain")).CaseId);
    }

    [Fact]
    public async Task AMessageStaffUnlinkedIsNeverLinkedAgainByTheSweepButStaffMayLinkItAgain()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 31, registration: "GH78 IJK");
        var otherCaseId = await SeedCaseAsync(database, 32);
        await ApplyAsync(database, Message("m-1", At, "GH78 IJK is the car"));
        var messageId = await MessageIdAsync(database, "m-1");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        var link = new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(At));
        var unlink = new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(At.AddMinutes(1)));

        var made = await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], "asked by phone", "link-1"), CancellationToken.None);
        AssertCounts((1, 0), made);
        AssertCounts((0, 1), await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], "asked by phone", "link-1"), CancellationToken.None));
        AssertCounts((0, 1), await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], null, "link-2"), CancellationToken.None));

        var ended = await unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, "wrong Case", "unlink-1"), CancellationToken.None);
        Assert.False(ended.Replayed);
        Assert.True((await unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, "wrong Case", "unlink-1"), CancellationToken.None)).Replayed);
        Assert.Equal(
            WhatsAppCaseLinkError.LinkNotFound,
            await ErrorAsync(() => unlink.ExecuteAsync(new(Staff, otherCaseId, messageId, null, "unlink-2"), CancellationToken.None)));
        var row = Assert.Single(await LinksOfAsync(database, "m-1"));
        Assert.Equal(Staff.SubjectId, row.LinkedByActor);
        Assert.Equal("asked by phone", row.LinkReason);
        Assert.Equal(At.AddMinutes(1), row.UnlinkedAtUtc);
        Assert.Equal("wrong Case", row.UnlinkReason);
        Assert.Equal(Staff.SubjectId, row.UnlinkedByActor);

        // The text names a registration one Case carries, but the message has a link row.
        Assert.Equal(new WhatsAppAssociationSummary(0, 0), await SweepOf(database).ExecuteAsync(100, CancellationToken.None));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));

        // The same key never relinks what was unlinked; a new key makes a new link.
        AssertCounts((0, 1), await link.ExecuteAsync(new(Staff, otherCaseId, [messageId], null, "link-1"), CancellationToken.None));
        AssertCounts((1, 0), await link.ExecuteAsync(new(Staff, caseId, [messageId], null, "link-3"), CancellationToken.None));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{otherCaseId:D}' AND EventKind = N'whatsapp_message_unlinked'"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{otherCaseId:D}' AND EventKind = N'whatsapp_message_linked'"));
    }

    [Fact]
    public async Task ManyMessagesAreLinkedTogetherOrNotAtAllAndAnArchivedOrUnknownCaseTakesNone()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 41);
        var closedId = await SeedCaseAsync(database, 42, linkable: false);
        await ApplyAsync(database, Message("m-1", At, "one"), Message("m-2", At.AddMinutes(5), "two"));
        var first = await MessageIdAsync(database, "m-1");
        var second = await MessageIdAsync(database, "m-2");
        var link = new LinkWhatsAppMessagesToCase(new EfWhatsAppCaseAssociationStore(Factory(database)), new FixedTimeProvider(At));

        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotLinkable,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, closedId, [first], null, "k-1"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotFound,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, Guid.NewGuid(), [first], null, "k-2"), CancellationToken.None)));
        Assert.Equal(
            WhatsAppCaseLinkError.MessageNotFound,
            await ErrorAsync(() => link.ExecuteAsync(new(Staff, caseId, [first, Guid.NewGuid()], null, "k-3"), CancellationToken.None)));
        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));

        AssertCounts((2, 0), await link.ExecuteAsync(new(Staff, caseId, [first, second], null, "k-4"), CancellationToken.None));
        Assert.Equal(
            "staff",
            await database.ScalarAsync<string>("SELECT TOP 1 LinkReason FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_message_linked'"));
    }

    [Fact]
    public async Task ALinkedMessageIsKeptPastRetentionWhetherItsLinkStandsOrWasEnded()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 51, registration: "KL90 MNO");
        await ApplyAsync(
            database,
            Message("m-linked", At.AddDays(-30), "KL90 MNO"),
            Message("m-unlinked", At.AddDays(-30).AddHours(1), "free text"),
            Message("m-chatter", At.AddDays(-30).AddHours(2), "free text"));
        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);
        var unlinked = await MessageIdAsync(database, "m-unlinked");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        await new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(At))
            .ExecuteAsync(new(Staff, caseId, [unlinked], null, "p-1"), CancellationToken.None);
        await new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(At))
            .ExecuteAsync(new(Staff, caseId, unlinked, null, "p-2"), CancellationToken.None);

        var purged = await new EfWhatsAppStore(Factory(database)).PurgeExpiredAsync(At.AddDays(-14), 500, CancellationToken.None);

        Assert.Equal(1, purged.DeletedMessages);
        Assert.Equal(
            "m-linked,m-unlinked",
            await database.ScalarAsync<string>(
                "SELECT STRING_AGG(ProviderMessageId, N',') WITHIN GROUP (ORDER BY ProviderMessageId) FROM RetainedWhatsAppMessages"));
    }

    [Fact]
    public async Task NewlyRetainedMessagesLinkAheadOfAnUndecidedBacklogAcrossTicksAndMessagesWhoseCaseComesLaterStillLink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await ApplyAtAsync(
            database,
            At,
            Message("old-1", At, "hello"),
            Message("old-2", At.AddSeconds(10), "checking"),
            Message("old-3", At.AddSeconds(20), "still checking"),
            Message("old-4", At.AddSeconds(30), "thanks"),
            Message("old-5", At.AddSeconds(40), "noted"),
            Message("old-6", At.AddSeconds(50), "ok"),
            Message("old-waiting", At.AddMinutes(1), "car is EF34 GHI"));
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        var cursor = new WhatsAppAssociationSweepCursor();

        // Tick 1 reads the newest 2 (old-waiting, old-6) and the oldest 2 (old-1, old-2); no Case exists yet.
        var tick1 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(10)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(new WhatsAppAssociationSummary(4, 0), tick1);
        Assert.Empty(await LinksOfAsync(database, "old-waiting"));

        // Tick 2 sees a photograph with no evidence of its own.
        await ApplyAtAsync(
            database,
            At.AddMinutes(10).AddSeconds(20),
            Message("photo-first", At.AddMinutes(10).AddSeconds(20), null) with { AuthorJid = Author, MessageType = "image" });
        var tick2 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(11)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(0, tick2.Linked);
        Assert.Empty(await LinksOfAsync(database, "photo-first"));

        // The plate text is stamped before Tick 2 started (in-flight commit / clock skew) and arrives for Tick 3.
        var caseNow = await SeedCaseAsync(database, 61, registration: "AB12 CDE");
        await ApplyAtAsync(
            database,
            At.AddMinutes(10).AddSeconds(55),
            Message("plate-second", At.AddMinutes(10).AddSeconds(55), "photos for AB12 CDE") with { AuthorJid = Author });
        var tick3 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(12)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(1, tick3.Linked);
        Assert.Equal(caseNow, Assert.Single(await LinksOfAsync(database, "plate-second")).CaseId);

        // The photograph remains unlinked even after the nearby text has
        // linked. The circular pass finds the older text's newly created Case.
        var caseLater = await SeedCaseAsync(database, 62, registration: "EF34 GHI");
        var tick4 = await new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddMinutes(13)))
            .ExecuteAsync(2, CancellationToken.None);
        Assert.Equal(1, tick4.Linked);
        Assert.Empty(await LinksOfAsync(database, "photo-first"));
        Assert.Equal(caseLater, Assert.Single(await LinksOfAsync(database, "old-waiting")).CaseId);
    }

    [Fact]
    public async Task TheOldestPassBackfillsAMergedRecordsPhotographAndItsSurroundingChatOnce()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 71, registration: "ST34 UVW");
        await ApplyAsync(database, Image("m-shot", At, null), Message("m-chatter", At.AddMinutes(1), "no plate"));
        await AddMergedRecordAsync(database, "m-shot", caseId);

        var cursor = new WhatsAppAssociationSweepCursor { LastRunUtc = At.AddDays(1) };
        var sweep = new AssociateRetainedWhatsAppWithCase(
            new EfWhatsAppCaseAssociationStore(Factory(database)), cursor, new FixedTimeProvider(At.AddDays(1)));
        Assert.Equal(new WhatsAppAssociationSummary(2, 2), await sweep.ExecuteAsync(100, CancellationToken.None));
        Assert.Equal(new WhatsAppAssociationSummary(0, 0), await sweep.ExecuteAsync(100, CancellationToken.None));

        var link = Assert.Single(await LinksOfAsync(database, "m-shot"));
        Assert.Equal(caseId, link.CaseId);
        Assert.Equal("whatsapp-association", link.LinkedByActor);
        Assert.Equal("image_on_case", link.LinkReason);
        Assert.Equal(WhatsAppCaseAssociationPolicy.PolicyKey, link.PolicyKey);
        Assert.Equal(5, link.PolicyVersion);
        var nearby = Assert.Single(await LinksOfAsync(database, "m-chatter"));
        Assert.Equal(caseId, nearby.CaseId);
        Assert.Equal("image_correspondence", nearby.LinkReason);
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'case' AND AggregateId = N'{caseId:D}' AND EventKind = N'whatsapp_message_linked' AND PolicyVersion = N'whatsapp-case-association/v5'"));
    }

    [Fact]
    public async Task AMergeLinksItsOwnPhotographsAndNearbyTextVideoAndFilesButNeverAnotherPicture()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 91, registration: "ST34 UVW");
        await ApplyAsync(database,
            Image("own", At, null),
            Message("text", At.AddMinutes(1), "Thank you"),
            Message("video", At.AddMinutes(2), "Short clip") with { MessageType = "video", MimeType = "video/mp4" },
            Message("file", At.AddMinutes(3), "Estimate") with { MessageType = "document", MimeType = "application/pdf" },
            Image("other-photo", At.AddMinutes(4), null),
            Message("other-file", At.AddMinutes(5), "Another car") with { MessageType = "document", MimeType = "image/png" });

        await MergeRecordAsync(database, "own", caseId, new FixedTimeProvider(At.AddMinutes(30)));

        Assert.Equal("image_on_case", Assert.Single(await LinksOfAsync(database, "own")).LinkReason);
        string[] nearbyMessages = ["text", "video", "file"];
        foreach (var nearby in nearbyMessages)
        {
            var link = Assert.Single(await LinksOfAsync(database, nearby));
            Assert.Equal(caseId, link.CaseId);
            Assert.Equal("image_correspondence", link.LinkReason);
        }
        Assert.Empty(await LinksOfAsync(database, "other-photo"));
        Assert.Empty(await LinksOfAsync(database, "other-file"));
    }

    [Fact]
    public async Task APictureThatArrivesAfterTheMergeStaysUnlinkedWhileLateTextLinks()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var token = CancellationToken.None;
        var caseId = await SeedCaseAsync(database, 92, registration: "ST34 UVW");
        await ApplyAsync(database, Image("own", At, null));
        await AddMergedRecordAsync(database, "own", caseId);
        Assert.Equal(1, (await SweepOf(database).ExecuteAsync(50, token)).Linked);

        await ApplyAtAsync(database, At.AddHours(2),
            Message("late-text", At.AddMinutes(10), "Thanks"),
            Image("late-photo", At.AddMinutes(11), null));
        var cursor = new WhatsAppAssociationSweepCursor
        {
            LastRunUtc = At.AddHours(2), After = new(At.AddDays(1), Guid.NewGuid())
        };
        var recent = new AssociateRetainedWhatsAppWithCase(
            new EfWhatsAppCaseAssociationStore(Factory(database)), cursor, new FixedTimeProvider(At.AddHours(2)));

        Assert.Equal(1, (await recent.ExecuteAsync(50, token)).Linked);
        Assert.Equal("image_correspondence", Assert.Single(await LinksOfAsync(database, "late-text")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "late-photo"));
    }

    [Fact]
    public async Task PhotographsChosenFarApartLinkTheChatNearEachAndNothingBetween()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 93, registration: "ST34 UVW");
        await ApplyAsync(database,
            Image("first", At, null),
            Message("near-first", At.AddMinutes(1), "Front"),
            Message("middle", At.AddHours(2), "Lunch"),
            Image("middle-photo", At.AddHours(2).AddMinutes(1), null),
            Image("second", At.AddHours(4), null),
            Message("near-second", At.AddHours(4).AddMinutes(14), "Rear"),
            Message("beyond", At.AddHours(4).AddMinutes(16), "Later"));
        var firstId = await MessageIdAsync(database, "first");
        // One record's photographs sent far apart, as a staff-chosen set holds them.
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.GroupToken(firstId)}' WHERE ProviderMessageId = N'second'");

        await MergeRecordAsync(database, "first", caseId, new FixedTimeProvider(At.AddHours(6)));

        Assert.Equal("image_on_case", Assert.Single(await LinksOfAsync(database, "first")).LinkReason);
        Assert.Equal("image_on_case", Assert.Single(await LinksOfAsync(database, "second")).LinkReason);
        Assert.Equal("image_correspondence", Assert.Single(await LinksOfAsync(database, "near-first")).LinkReason);
        Assert.Equal("image_correspondence", Assert.Single(await LinksOfAsync(database, "near-second")).LinkReason);
        Assert.Empty(await LinksOfAsync(database, "middle"));
        Assert.Empty(await LinksOfAsync(database, "middle-photo"));
        Assert.Empty(await LinksOfAsync(database, "beyond"));
    }

    [Fact]
    public async Task ACorrectedPhotographTimeAfterDiscoveryIsRediscoveredBeforeAnyChatIsLinked()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 94, registration: "ST34 UVW");
        await ApplyAsync(database,
            Image("first", At, null),
            Message("old-text", At.AddMinutes(50), "Thank you"),
            Image("middle", At.AddHours(1), null),
            Image("last", At.AddHours(2), null));
        var firstId = await MessageIdAsync(database, "first");
        await database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'{WhatsAppBurstIntake.GroupToken(firstId)}' WHERE ProviderMessageId IN (N'middle', N'last')");
        var receipt = await AddReceiptAsync(database, firstId);
        await PointMessageAtReceiptAsync(database, "first", receipt);
        var record = await AddRecordAsync(database, receipt, null);
        await AssociateAsync(database, receipt, caseId, active: true, staff: true);
        // A reader corrects the middle photograph's time once discovery has
        // finished and before the merge locks any message: the text at 50
        // minutes was inside the old stretch and is outside every new one.
        var reads = new MergeReads(beforeFirstLock: () => database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET TimestampUtc = DATEADD(minute, 20, TimestampUtc) WHERE ProviderMessageId = N'middle'"));
        var store = new EfImageIntakeStore(Factory(database, reads), new FixedTimeProvider(At.AddHours(3)));

        await store.MergeAsync(new(record, caseId, ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
            "merge-corrected-time", "Complete the linked record.", 1, ExpectedStaffOriginAssociationVersion: 0),
            CancellationToken.None);

        Assert.Empty(await LinksOfAsync(database, "old-text"));
        foreach (var photograph in new List<string> { "first", "middle", "last" })
        {
            Assert.Equal("image_on_case", Assert.Single(await LinksOfAsync(database, photograph)).LinkReason);
        }
    }

    private static async Task MergeRecordAsync(
        LocalDbTestDatabase database, string anchor, Guid caseId, TimeProvider time)
    {
        var receipt = await AddReceiptAsync(database, await MessageIdAsync(database, anchor));
        await PointMessageAtReceiptAsync(database, anchor, receipt);
        var record = await AddRecordAsync(database, receipt, null);
        await AssociateAsync(database, receipt, caseId, active: true, staff: true);
        await new EfImageIntakeStore(Factory(database), time).MergeAsync(
            new(record, caseId, ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                "merge-" + anchor, "Complete the linked record.", 1, ExpectedStaffOriginAssociationVersion: 0),
            CancellationToken.None);
    }

    [Fact]
    public async Task MarkedMessagesWithoutAnyWindowNeedNoWriteOrIndividualEvidenceReads()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var token = CancellationToken.None;
        await ApplyAsync(database, Message("first", At, "AB12 CDE"), Message("second", At.AddMinutes(1), "AB12 CDE"));
        Guid[] ids = [await MessageIdAsync(database, "first"), await MessageIdAsync(database, "second")];
        await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(Staff, ids, WhatsAppTriageDecision.NoCaseNeeded, null, "mark-older"), At.AddMinutes(2), token);
        var reads = new MergeReads();
        var store = new EfWhatsAppCaseAssociationStore(Factory(database, reads));
        var sweep = new AssociateRetainedWhatsAppWithCase(store, new(), new FixedTimeProvider(At.AddMinutes(3)));

        Assert.Equal(new WhatsAppAssociationSummary(2, 0), await sweep.ExecuteAsync(1, token));

        Assert.Equal(2, reads.WindowSearches);
        Assert.Equal(0, reads.Locks);
        Assert.Equal(0, reads.SearchesInTransaction);
        // Two position pages and two bounded window searches. Neither mark
        // falls through to a fresh, single-row evidence read.
        Assert.Equal(4, reads.MessageReads);
    }

    [Fact]
    public async Task LateMessagesUseSentTimeAndTheInclusiveWindowRegardlessOfMarkAndUnlinkStands()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var token = CancellationToken.None;
        var caseId = await SeedCaseAsync(database, 83);
        var other = await SeedCaseAsync(database, 84);
        await ApplyAsync(database, Image("photo", At, null));
        await AddMergedRecordAsync(database, "photo", caseId);
        var sweep = SweepOf(database);
        Assert.Equal(1, (await sweep.ExecuteAsync(50, token)).Linked);

        await ApplyAtAsync(database, At.AddHours(2),
            Message("before", At.AddMinutes(-15), "Before"),
            Message("after", At.AddMinutes(15), "After"),
            Message("too-late", At.AddMinutes(15).AddSeconds(1), "Too late"),
            Message("existing", At.AddMinutes(6), "Another Case"),
            Hidden("another-chat", At, "Elsewhere"),
            Message("revoked", At, "Removed"));
        var before = await MessageIdAsync(database, "before");
        var after = await MessageIdAsync(database, "after");
        var late = await MessageIdAsync(database, "too-late");
        var existing = await MessageIdAsync(database, "existing");
        await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(Staff, [before, after, late], WhatsAppTriageDecision.NoCaseNeeded, null, "mark-nearby"),
            At.AddHours(2), token);
        await database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = TimestampUtc WHERE ProviderMessageId = N'revoked'");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        await store.LinkAsync(new(Staff, other, [existing], null, "already-linked"), At, token);
        var cursor = new WhatsAppAssociationSweepCursor
        {
            LastRunUtc = At.AddHours(2), After = new(At.AddDays(1), Guid.NewGuid())
        };
        var recent = new AssociateRetainedWhatsAppWithCase(store, cursor, new FixedTimeProvider(At.AddHours(2)));
        Assert.Equal(2, (await recent.ExecuteAsync(50, token)).Linked);
        Assert.Equal(caseId, Assert.Single(await LinksOfAsync(database, "before")).CaseId);
        Assert.Equal("image_correspondence", Assert.Single(await LinksOfAsync(database, "after")).LinkReason);
        Assert.Equal("NoCaseNeeded", await database.ScalarAsync<string>(
            $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{after:D}'"));
        Assert.Equal(other, Assert.Single(await LinksOfAsync(database, "existing")).CaseId);
        Assert.Empty(await LinksOfAsync(database, "too-late"));
        Assert.Empty(await LinksOfAsync(database, "another-chat"));
        Assert.Empty(await LinksOfAsync(database, "revoked"));

        await store.UnlinkAsync(new(Staff, caseId, after, "Staff ended it", "unlink-nearby"), At.AddHours(3), token);
        var reads = new MergeReads();
        var again = new AssociateRetainedWhatsAppWithCase(
            new EfWhatsAppCaseAssociationStore(Factory(database, reads)), new(), new FixedTimeProvider(At.AddHours(3)));
        Assert.Equal(0, (await again.ExecuteAsync(50, token)).Linked);
        // One message has the right time but a different chat. The other
        // has the right chat but is a second late. Neither is locked.
        Assert.Equal(0, reads.Locks);
        Assert.NotNull(Assert.Single(await LinksOfAsync(database, "after")).UnlinkedAtUtc);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ANewMergeChecksEarlierWindowsForAChatMessageThatHasNotYetBeenSwept(bool sameCase, bool archived)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var first = await SeedCaseAsync(database, 81, registration: "ST34 UVW");
        var second = sameCase ? first : await SeedCaseAsync(database, 82, registration: "AB12 CDE");
        await ApplyAsync(database, Image("earlier", At, null));
        await AddMergedRecordAsync(database, "earlier", first);
        if (archived)
        {
            await database.ExecuteAsync(
                $"UPDATE CaseWorkflows SET ArchivedAtUtc = '2031-05-06', ArchivedByKind = 'Staff', ArchivedBySubjectId = '{Guid.NewGuid():D}', ArchivedByRolesJson = '[]', ArchiveReason = 'Archived for test' WHERE CaseId = '{first:D}'");
        }
        // The first merge is on disk. Its photograph still has no link.
        // Now another burst merges before the next sweep.
        await ApplyAsync(database,
            Message("between", At.AddMinutes(5), "Can you see these?"),
            Image("newer", At.AddMinutes(10), null),
            Message("only-newer", At.AddMinutes(20), "Thank you"));
        var receipt = await AddReceiptAsync(database, await MessageIdAsync(database, "newer"));
        await PointMessageAtReceiptAsync(database, "newer", receipt);
        var imageId = await AddRecordAsync(database, receipt, null);
        await AssociateAsync(database, receipt, second, active: true, staff: true);
        var reads = new MergeReads(loseFirstWrite: true);
        var store = new EfImageIntakeStore(Factory(database, reads), new FixedTimeProvider(At.AddMinutes(25)));
        var request = new MergeImageInitiatedCaseRequest(imageId, second, ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
            "merge-later", "Complete the linked record.", 1, ExpectedStaffOriginAssociationVersion: 0);

        await store.MergeAsync(request, CancellationToken.None);
        await store.MergeAsync(request, CancellationToken.None);

        // The first write lost its race. A fresh search preceded the retry.
        // Replaying the committed operation reads no chat and writes no links.
        Assert.Equal(2, reads.WindowSearches);
        Assert.Equal(2, reads.Locks);
        Assert.True(reads.BurstSearches >= 2);
        Assert.Equal(0, reads.SearchesInTransaction);
        Assert.Equal(IsolationLevel.Serializable, reads.LockIsolation);
        var prior = await LinksOfAsync(database, "earlier");
        if (archived)
        {
            Assert.Empty(prior);
        }
        else
        {
            var earlier = Assert.Single(prior);
            Assert.Equal(first, earlier.CaseId);
            Assert.Equal("image_on_case", earlier.LinkReason);
        }
        var newer = Assert.Single(await LinksOfAsync(database, "newer"));
        Assert.Equal(second, newer.CaseId);
        Assert.Equal("image_on_case", newer.LinkReason);
        Assert.Equal(second, Assert.Single(await LinksOfAsync(database, "only-newer")).CaseId);
        var common = await LinksOfAsync(database, "between");
        if (sameCase)
        {
            Assert.Equal(first, Assert.Single(common).CaseId);
        }
        else
        {
            Assert.Empty(common);
        }
    }

    [Fact]
    public async Task ConcurrentMergesInSeparateChatsKeepTheirOwnLinksAndAConcurrentMark()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var token = CancellationToken.None;
        var first = await SeedCaseAsync(database, 86, registration: "ST34 UVW");
        var second = await SeedCaseAsync(database, 87, registration: "AB12 CDE");
        await ApplyAsync(database, Image("one", At, null), Message("text", At.AddMinutes(1), "Thank you"),
            Image("two", At, null) with { ChatJid = HiddenChatJid });
        var text = await MessageIdAsync(database, "text");
        var time = new FixedTimeProvider(At.AddMinutes(3));
        var reads = new MergeReads(beforeFirstLock: () => new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(Staff, [text], WhatsAppTriageDecision.NoCaseNeeded, null, "mark-during-merge"), At.AddMinutes(2), token));

        async Task<MergeImageInitiatedCaseRequest> PrepareAsync(Guid destination, string photo)
        {
            var receipt = await AddReceiptAsync(database, await MessageIdAsync(database, photo));
            await PointMessageAtReceiptAsync(database, photo, receipt);
            var id = await AddRecordAsync(database, receipt, null);
            await AssociateAsync(database, receipt, destination, active: true, staff: true);
            return new(id, destination, ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
                "merge-" + photo, "Complete the linked record.", 1, ExpectedStaffOriginAssociationVersion: 0);
        }

        var one = await PrepareAsync(first, "one");
        var two = await PrepareAsync(second, "two");
        await Task.WhenAll(
            new EfImageIntakeStore(Factory(database, reads), time).MergeAsync(one, token),
            new EfImageIntakeStore(Factory(database), time).MergeAsync(two, token));

        Assert.True(reads.Locks > 0);
        Assert.Equal(IsolationLevel.Serializable, reads.LockIsolation);
        Assert.Equal(first, Assert.Single(await LinksOfAsync(database, "one")).CaseId);
        Assert.Equal(first, Assert.Single(await LinksOfAsync(database, "text")).CaseId);
        Assert.Equal(second, Assert.Single(await LinksOfAsync(database, "two")).CaseId);
        Assert.Equal("NoCaseNeeded", await database.ScalarAsync<string>(
            $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{text:D}'"));
    }

    [Fact]
    public async Task RevokingTheAnchorAfterDiscoveryCannotLinkOrphanedChat()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 85, registration: "ST34 UVW");
        await ApplyAsync(database, Image("anchor", At, null), Message("neighbour", At.AddMinutes(2), "Thank you"));
        var receipt = await AddReceiptAsync(database, await MessageIdAsync(database, "anchor"));
        await PointMessageAtReceiptAsync(database, "anchor", receipt);
        var record = await AddRecordAsync(database, receipt, null);
        await AssociateAsync(database, receipt, caseId, active: true, staff: true);
        // The independent writer can commit here because discovery has
        // finished and the merge has yet to lock any message.
        var reads = new MergeReads(beforeFirstLock: () => database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = TimestampUtc WHERE ProviderMessageId = N'anchor'"));
        var store = new EfImageIntakeStore(Factory(database, reads), new FixedTimeProvider(At.AddMinutes(5)));

        var merged = await store.MergeAsync(new(record, caseId, ActionActor.SystemWorker(ImageIntakeAutomation.ActorId),
            "merge-after-revoke", "Complete the linked record.", 1, ExpectedStaffOriginAssociationVersion: 0),
            CancellationToken.None);

        Assert.Equal(1, reads.Locks);
        Assert.Equal(ImageInitiatedCaseState.MergedIntoInstructionCase, merged.State);
        Assert.Empty(await LinksOfAsync(database, "anchor"));
        Assert.Empty(await LinksOfAsync(database, "neighbour"));
    }

    [Fact]
    public async Task ARecordWhoseMergeDidNotCompleteLinksNothingThoughItsReceiptStandsAssociated()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 72, registration: "ST34 UVW");
        await ApplyAsync(database, Image("m-shot", At, null));
        // The pairing writes a receipt association per member before the merge,
        // which then failed or gave way: the record still awaits its Case.
        var receiptId = await AddReceiptAsync(database);
        await AddRecordAsync(database, receiptId, mergedInto: null);
        await AssociateAsync(database, receiptId, caseId, active: true);
        await PointMessageAtReceiptAsync(database, "m-shot", receiptId);

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Empty(await LinksOfAsync(database, "m-shot"));
    }

    [Fact]
    public async Task AMergedPhotographReachesItsCaseEvenWhenTheTextNamesAnother()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var mergedInto = await SeedCaseAsync(database, 73, registration: "ST34 UVW");
        var named = await SeedCaseAsync(database, 74, claimToken: "CLAIM-77001");
        await ApplyAsync(database, Image("m-shot", At, "ref CLAIM-77001, photos attached"));
        await AddMergedRecordAsync(database, "m-shot", mergedInto);

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        Assert.Equal(mergedInto, Assert.Single(await LinksOfAsync(database, "m-shot")).CaseId);
        Assert.NotEqual(named, mergedInto);
    }

    [Fact]
    public async Task AStaffUnlinkedMessageIsNotLinkedAgainThoughItsImageIsOnTheCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 75, registration: "ST34 UVW");
        var otherCaseId = await SeedCaseAsync(database, 76);
        await ApplyAsync(database, Image("m-shot", At, null));
        await AddMergedRecordAsync(database, "m-shot", caseId);
        var messageId = await MessageIdAsync(database, "m-shot");
        var store = new EfWhatsAppCaseAssociationStore(Factory(database));
        await new LinkWhatsAppMessagesToCase(store, new FixedTimeProvider(At))
            .ExecuteAsync(new(Staff, otherCaseId, [messageId], "asked by phone", "link-1"), CancellationToken.None);
        await new UnlinkWhatsAppMessageFromCase(store, new FixedTimeProvider(At.AddMinutes(1)))
            .ExecuteAsync(new(Staff, otherCaseId, messageId, "wrong Case", "unlink-1"), CancellationToken.None);

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        var ended = Assert.Single(await LinksOfAsync(database, "m-shot"));
        Assert.Equal(otherCaseId, ended.CaseId);
        Assert.NotNull(ended.UnlinkedAtUtc);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
    }

    [Fact]
    public async Task AReversedAssociationAfterTheMergeLeavesTheLinkOnTheMergedCase()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var mergedInto = await SeedCaseAsync(database, 77, registration: "ST34 UVW");
        var reassignedTo = await SeedCaseAsync(database, 78);
        await ApplyAsync(database, Image("m-shot", At, null));
        var receiptId = await AddReceiptAsync(database, await MessageIdAsync(database, "m-shot"));
        await AddRecordAsync(database, receiptId, mergedInto);
        // The receipt's association was reversed and moved to another Case after
        // the merge; the photographs stayed where the merge filed them.
        await AssociateAsync(database, receiptId, reassignedTo, active: false);
        await PointMessageAtReceiptAsync(database, "m-shot", receiptId);

        await SweepOf(database).ExecuteAsync(100, CancellationToken.None);

        var link = Assert.Single(await LinksOfAsync(database, "m-shot"));
        Assert.Equal(mergedInto, link.CaseId);
        Assert.Equal("image_on_case", link.LinkReason);
        var records = new EfImageIntakeStore(Factory(database));
        Assert.Equal(receiptId, Assert.Single(await records.ListForCaseAsync(mergedInto, CancellationToken.None)).OriginReceiptId);
        Assert.Empty(await records.ListForCaseAsync(reassignedTo, CancellationToken.None));
    }

    [Fact]
    public async Task AnEligibleOnlyLinkLeavesEveryIneligibleMessageReportsEachAndLetsTheRulesOwnCaseThrough()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rulesCase = await SeedCaseAsync(database, 61, registration: "GH78 IJK");
        var anotherRulesCase = await SeedCaseAsync(database, 62, registration: "MN12 OPQ");
        var target = await SeedCaseAsync(database, 63);
        await ApplyAsync(
            database,
            // "standing" links to another Case ten seconds earlier. Its
            // link cannot veto the guarded link of "ok" to the target.
            Message("ok", At.AddMinutes(18).AddSeconds(10), "thanks"),
            Message("same", At.AddMinutes(3), "GH78 IJK is the car"),
            Message("elsewhere", At.AddMinutes(6), "MN12 OPQ please"),
            Message("decided", At.AddMinutes(9), "decided"),
            Message("revoked", At.AddMinutes(12), "revoked") with { RevokedAtUtc = At.AddMinutes(13) },
            Message("ended", At.AddMinutes(15), "ended"),
            Message("standing", At.AddMinutes(18), "standing"),
            Message("stale", At.AddMinutes(21), "stale"),
            Hidden("hidden", At.AddMinutes(24), "hidden"),
            Message("oncase", At.AddMinutes(27), "on the Case already"),
            Message("triage-target", At.AddMinutes(30), "for the Triage"));
        await database.ExecuteAsync(
            $"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{HiddenChatJid}'");
        var association = new EfWhatsAppCaseAssociationStore(Factory(database));
        var link = new LinkWhatsAppMessagesToCase(association, new FixedTimeProvider(At.AddHours(1)));
        var unlink = new UnlinkWhatsAppMessageFromCase(association, new FixedTimeProvider(At.AddHours(1)));
        var ids = await Task.WhenAll(EligibleLinkNames.Select(name => MessageIdAsync(database, name)));
        await link.ExecuteAsync(new(Staff, rulesCase, [ids[5]], null, "set-up-ended"), CancellationToken.None);
        await unlink.ExecuteAsync(new(Staff, rulesCase, ids[5], "wrong Case", "set-up-unlink"), CancellationToken.None);
        await link.ExecuteAsync(new(Staff, rulesCase, [ids[6]], null, "set-up-standing"), CancellationToken.None);
        await link.ExecuteAsync(new(Staff, target, [ids[9]], null, "set-up-oncase"), CancellationToken.None);
        await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(ActionActor.Automation("grant-1"), [ids[3]], WhatsAppTriageDecision.NoCaseNeeded, null, "set-up-mark"),
            At.AddMinutes(20),
            CancellationToken.None);

        // The caller read each message at the version its row gives now, but has lost track of
        // one (a stale version) and names one Pegasus never held, with a version as it read it.
        var versions = ids.ToDictionary(id => id, _ => 1L);
        versions[ids[7]] = 2;
        var missing = Guid.NewGuid();
        versions[missing] = 1;

        var made = await link.ExecuteAsync(
            new WhatsAppManualCaseLink(Staff, target, [.. ids, missing], "the classifier's link", "eligible-1", EligibleOnly: true, ExpectedVersions: versions),
            CancellationToken.None);

        Assert.Equal(1, made.Linked);
        Assert.Equal(1, made.AlreadyLinked);
        var byId = ids.Select((id, index) => (id, name: EligibleLinkNames[index]))
            .ToDictionary(item => item.id, item => item.name);
        Assert.Equal(
            new[]
            {
                ("ok", "Linked"), ("same", "RulePointsElsewhere"), ("elsewhere", "RulePointsElsewhere"), ("decided", "Decided"),
                ("revoked", "Revoked"), ("ended", "WasUnlinked"), ("standing", "StandsLinked"), ("stale", "Changed"),
                ("hidden", "HiddenChat"), ("oncase", "AlreadyLinked"), (missing.ToString("N"), "NotFound")
            },
            made.Messages.Select(item => (byId.GetValueOrDefault(item.MessageId, missing.ToString("N")), item.Outcome.ToString())).ToArray());
        // Only "ok" is linked so far; "same" waits for the rule's own Case below.
        Assert.Equal(
            Staff.SubjectId.ToString(),
            await database.ScalarAsync<string>(
                $"SELECT LinkedByActor FROM WhatsAppMessageCaseLinks WHERE MessageId = '{ids[0]:D}' AND UnlinkedAtUtc IS NULL"));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateId = N'{target:D}' AND EventKind = N'whatsapp_message_linked' AND CorrelationId = N'eligible-1'"));

        // A link to the Case the rule's evidence names proceeds: it is the rule's own effect, sooner.
        var toTheRulesCase = await link.ExecuteAsync(
            new WhatsAppManualCaseLink(Staff, rulesCase, [ids[1]], null, "eligible-1b", EligibleOnly: true, ExpectedVersions: new Dictionary<Guid, long> { [ids[1]] = 1 }),
            CancellationToken.None);
        AssertCounts((1, 0), toTheRulesCase);
        Assert.Equal(WhatsAppLinkMessageOutcome.Linked, Assert.Single(toTheRulesCase.Messages).Outcome);
        Assert.Equal(Staff.SubjectId.ToString(), await database.ScalarAsync<string>(
            $"SELECT LinkedByActor FROM WhatsAppMessageCaseLinks WHERE MessageId = '{ids[1]:D}' AND UnlinkedAtUtc IS NULL"));

        // Four undecided messages and one mark are read for completed merges.
        // Only the undecided messages can take an ordinary rule link.
        Assert.Equal(new WhatsAppAssociationSummary(5, 1), await SweepOf(database).ExecuteAsync(100, CancellationToken.None));
        Assert.Empty(await LinksOfAsync(database, "decided"));
        Assert.Equal(anotherRulesCase, Assert.Single(await LinksOfAsync(database, "elsewhere")).CaseId);
        Assert.Single(await LinksOfAsync(database, "same"));

        // A Case that ended after the caller read it takes no link from the caller; staff still link to it.
        var ended = await SeedCaseAsync(database, 64);
        await database.ExecuteAsync($"UPDATE CaseWorkflows SET State = 'PrincipalCancelled' WHERE CaseId = '{ended:D}'");
        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotLinkable,
            await ErrorAsync(() => link.ExecuteAsync(
                new WhatsAppManualCaseLink(Staff, ended, [ids[7]], null, "eligible-1c", EligibleOnly: true,
                    ExpectedVersions: new Dictionary<Guid, long> { [ids[7]] = 1 }),
                CancellationToken.None)));
        AssertCounts((1, 0), await link.ExecuteAsync(new(Staff, ended, [ids[7]], null, "staff-ended"), CancellationToken.None));

        // A Triage Case has no workflow and is not the classifier's target, nor is a Case with neither; staff link to a Triage Case.
        var triageCase = await SeedCaseAsync(database, 65, linkable: false);
        var noWorkflow = await SeedCaseAsync(database, 66, linkable: false);
        await using (var context = await database.CreateContextAsync())
        {
            context.Triage.Add(new TriageEntity
            {
                CaseId = triageCase,
                NormalizedVehicleRegistration = "AB12CDE",
                State = "open",
                CreatedAtUtc = At,
                CreationOperationKey = $"triage:{triageCase:N}",
                Version = 0,
                ConcurrencyToken = Guid.NewGuid()
            });
            await context.SaveChangesAsync();
        }

        var triageTarget = await MessageIdAsync(database, "triage-target");
        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotLinkable,
            await ErrorAsync(() => link.ExecuteAsync(
                new WhatsAppManualCaseLink(Staff, triageCase, [triageTarget], null, "eligible-1d", EligibleOnly: true,
                    ExpectedVersions: new Dictionary<Guid, long> { [triageTarget] = 1 }),
                CancellationToken.None)));
        Assert.Equal(
            WhatsAppCaseLinkError.CaseNotLinkable,
            await ErrorAsync(() => link.ExecuteAsync(
                new WhatsAppManualCaseLink(Staff, noWorkflow, [triageTarget], null, "eligible-1e", EligibleOnly: true,
                    ExpectedVersions: new Dictionary<Guid, long> { [triageTarget] = 1 }),
                CancellationToken.None)));
        AssertCounts((1, 0), await link.ExecuteAsync(new(Staff, triageCase, [triageTarget], null, "staff-triage"), CancellationToken.None));
    }

    [Fact]
    public async Task AnEligibleOnlyMarkLeavesARevokedOrEverUnlinkedMessageAndOneTheRuleNames()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rulesCase = await SeedCaseAsync(database, 71, registration: "GH78 IJK");
        await ApplyAsync(
            database,
            // A standing link ten seconds earlier cannot block a mark.
            Message("chatter", At.AddMinutes(18).AddSeconds(10), "morning"),
            Message("revoked", At.AddMinutes(3), "revoked") with { RevokedAtUtc = At.AddMinutes(4) },
            Message("ended", At.AddMinutes(6), "ended"),
            Message("rule", At.AddMinutes(9), "GH78 IJK thanks"),
            Message("stale", At.AddMinutes(12), "stale"),
            Hidden("hidden", At.AddMinutes(15), "hidden"),
            Message("standing", At.AddMinutes(18), "standing"),
            Message("decided", At.AddMinutes(21), "decided"),
            Message("photo", At.AddMinutes(24), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("call", At.AddMinutes(27), null) with { MessageType = "call_log" },
            Message("photo-processing", At.AddMinutes(30), null) with { MessageType = "image", MimeType = "image/jpeg" },
            Message("photo-sibling-pending", At.AddMinutes(33), null) with { MessageType = "image", MimeType = "image/jpeg" });
        await database.ExecuteAsync(
            $"UPDATE WhatsAppChats SET AuditSeedCategory = N'Private' WHERE ChatJid = N'{HiddenChatJid}'");
        var association = new EfWhatsAppCaseAssociationStore(Factory(database));
        var endedId = await MessageIdAsync(database, "ended");
        await new LinkWhatsAppMessagesToCase(association, new FixedTimeProvider(At.AddHours(1)))
            .ExecuteAsync(new(Staff, rulesCase, [endedId], null, "set-up-ended"), CancellationToken.None);
        await new UnlinkWhatsAppMessageFromCase(association, new FixedTimeProvider(At.AddHours(1)))
            .ExecuteAsync(new(Staff, rulesCase, endedId, "wrong Case", "set-up-unlink"), CancellationToken.None);
        var standingId = await MessageIdAsync(database, "standing");
        await new LinkWhatsAppMessagesToCase(association, new FixedTimeProvider(At.AddHours(1)))
            .ExecuteAsync(new(Staff, rulesCase, [standingId], null, "set-up-standing"), CancellationToken.None);
        var decidedId = await MessageIdAsync(database, "decided");
        await new EfWhatsAppTriageStore(Factory(database)).MarkAsync(
            new(ActionActor.Automation("grant-1"), [decidedId], WhatsAppTriageDecision.PrePegasusCase, null, "set-up-mark"),
            At.AddMinutes(20),
            CancellationToken.None);

        // A photograph whose intake record still awaits its Case; one past the age gate whose work item is still
        // retrying, so its intake may yet merge; and a type that carries nothing a Case can be about.
        var photoReceipt = await AddReceiptAsync(database);
        await AddRecordAsync(database, photoReceipt, null);
        await PointMessageAtReceiptAsync(database, "photo", photoReceipt);
        var processingReceipt = await AddReceiptAsync(database);
        await AddIntakeChainAsync(database, processingReceipt, "retry_scheduled");
        await PointMessageAtReceiptAsync(database, "photo-processing", processingReceipt);

        // A burst before any outcome: this member's work is done, a sibling's is still pending.
        var doneReceipt = await AddReceiptAsync(database);
        var siblingReceipt = await AddReceiptAsync(database);
        var burst = await AddIntakeChainAsync(database, doneReceipt, "completed", group: Guid.NewGuid());
        await AddIntakeChainAsync(database, siblingReceipt, "pending", group: burst!.Value);
        await PointMessageAtReceiptAsync(database, "photo-sibling-pending", doneReceipt);
        await database.ExecuteAsync(
            "UPDATE RetainedWhatsAppMessages SET MediaBurstKey = N'wa-member' WHERE ProviderMessageId IN (N'photo', N'photo-processing', N'photo-sibling-pending')");

        var named = new[] { "chatter", "revoked", "ended", "rule", "stale", "hidden", "standing", "decided", "photo", "call", "photo-processing", "photo-sibling-pending" };
        var ids = await Task.WhenAll(named.Select(name => MessageIdAsync(database, name)));
        var byId = ids.Select((id, index) => (id, name: named[index])).ToDictionary(item => item.id, item => item.name);
        var versions = ids.ToDictionary(id => id, _ => 1L);
        versions[ids[4]] = 2;
        var missing = Guid.NewGuid();
        versions[missing] = 1;

        var made = await new MarkWhatsAppMessagesNoCase(new EfWhatsAppTriageStore(Factory(database)), new FixedTimeProvider(At.AddHours(2)))
            .ExecuteAsync(
                new WhatsAppMarkNoCase(Staff, [.. ids, missing], WhatsAppTriageDecision.NoCaseNeeded, "chatter", "eligible-2", EligibleOnly: true, ExpectedVersions: versions),
                CancellationToken.None);

        Assert.Equal(
            new[]
            {
                ("chatter", "Marked"), ("revoked", "Revoked"), ("ended", "WasUnlinked"), ("rule", "RulePointsElsewhere"),
                ("stale", "Changed"), ("hidden", "HiddenChat"), ("standing", "StandsLinked"), ("decided", "AlreadyDecided"),
                ("photo", "BurstPending"), ("call", "IneligibleType"), ("photo-processing", "BurstPending"),
                ("photo-sibling-pending", "BurstPending"), (missing.ToString("N"), "NotFound")
            },
            made.Select(item => (byId.GetValueOrDefault(item.MessageId, missing.ToString("N")), item.Outcome.ToString())).ToArray());
        Assert.Equal(
            ["NoCaseNeeded", "Undecided", "Undecided", "Undecided", "Undecided", "Undecided", "Undecided", "PrePegasusCase", "Undecided", "Undecided", "Undecided", "Undecided"],
            await Task.WhenAll(ids.Select(id => database.ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{id:D}'"))));
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM ActionHistory WHERE EventKind = N'whatsapp_message_marked' AND CorrelationId = N'eligible-2'"));

        // Seven undecided messages and both marks are read once. No completed
        // merge covers them, so neither mark can get an automatic link.
        Assert.Equal(new WhatsAppAssociationSummary(9, 1), await SweepOf(database).ExecuteAsync(100, CancellationToken.None));
        Assert.Empty(await LinksOfAsync(database, "chatter"));
        Assert.Empty(await LinksOfAsync(database, "decided"));
        Assert.Equal(rulesCase, Assert.Single(await LinksOfAsync(database, "rule")).CaseId);

        // Once the work item has failed for good, nothing more can come of the receipt: the photograph is offered and marked.
        await database.ExecuteAsync($"UPDATE IntakeWorkItems SET State = 'failed' WHERE ProcessedReceiptId = '{processingReceipt:D}'");
        var processingId = await MessageIdAsync(database, "photo-processing");
        var afterFailure = await new MarkWhatsAppMessagesNoCase(new EfWhatsAppTriageStore(Factory(database)), new FixedTimeProvider(At.AddHours(3)))
            .ExecuteAsync(
                new WhatsAppMarkNoCase(Staff, [processingId], WhatsAppTriageDecision.NoCaseNeeded, "chatter", "eligible-2b", EligibleOnly: true,
                    ExpectedVersions: new Dictionary<Guid, long> { [processingId] = 1 }),
                CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.Marked, Assert.Single(afterFailure).Outcome);

        // And once the sibling's work item completes, the burst is finished and its member may be marked.
        await database.ExecuteAsync($"UPDATE IntakeWorkItems SET State = 'completed' WHERE ProcessedReceiptId = '{siblingReceipt:D}'");
        var doneId = await MessageIdAsync(database, "photo-sibling-pending");
        var afterSibling = await new MarkWhatsAppMessagesNoCase(new EfWhatsAppTriageStore(Factory(database)), new FixedTimeProvider(At.AddHours(3)))
            .ExecuteAsync(
                new WhatsAppMarkNoCase(Staff, [doneId], WhatsAppTriageDecision.NoCaseNeeded, "chatter", "eligible-2c", EligibleOnly: true,
                    ExpectedVersions: new Dictionary<Guid, long> { [doneId] = 1 }),
                CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.Marked, Assert.Single(afterSibling).Outcome);
    }

    [Fact]
    public async Task OrdinaryLinkAndMarkRefuseARevokedMessageButAnExistingLinkCanEnd()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 82, registration: "GH78 IJK");
        await ApplyAsync(database, Message("revoke-before", At, "first"), Message("revoke-after", At.AddMinutes(1), "second"),
            Message("valid-link", At.AddMinutes(2), "link"), Message("valid-mark", At.AddMinutes(3), "mark"));
        var validLink = await MessageIdAsync(database, "valid-link");
        var validMark = await MessageIdAsync(database, "valid-mark");
        var before = await MessageIdAsync(database, "revoke-before");
        var after = await MessageIdAsync(database, "revoke-after");
        var association = new EfWhatsAppCaseAssociationStore(Factory(database));
        var link = new LinkWhatsAppMessagesToCase(association, new FixedTimeProvider(At.AddHours(1)));
        var mark = new MarkWhatsAppMessagesNoCase(new EfWhatsAppTriageStore(Factory(database)), new FixedTimeProvider(At.AddHours(1)));
        await link.ExecuteAsync(new(Staff, caseId, [after], null, "before-revocation"), CancellationToken.None);
        await database.ExecuteAsync("UPDATE RetainedWhatsAppMessages SET RevokedAtUtc = '2031-05-06T11:00:00+00:00' WHERE ProviderMessageId IN (N'revoke-before', N'revoke-after')");
        foreach (var actor in new[] { Staff, ActionActor.Automation("grant-revoked") })
        {
            var linkRefusal = await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() =>
                link.ExecuteAsync(new(actor, caseId, [before], null, "revoked-link"), CancellationToken.None));
            Assert.Equal(WhatsAppCaseLinkError.ActionNotApplicable, linkRefusal.Error);
            var markRefusal = await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() =>
                mark.ExecuteAsync(new(actor, [before], WhatsAppTriageDecision.NoCaseNeeded, null, "revoked-mark"), CancellationToken.None));
            Assert.Equal(WhatsAppCaseLinkError.ActionNotApplicable, markRefusal.Error);
        }
        var replay = await link.ExecuteAsync(new(Staff, caseId, [after], null, "before-revocation"), CancellationToken.None);
        Assert.Equal(WhatsAppLinkMessageOutcome.AlreadyLinked, Assert.Single(replay.Messages).Outcome);
        var newKeyRefusal = await Assert.ThrowsAsync<WhatsAppCaseLinkException>(() =>
            link.ExecuteAsync(new(Staff, caseId, [after], null, "after-revocation-new-key"), CancellationToken.None));
        Assert.Equal(WhatsAppCaseLinkError.ActionNotApplicable, newKeyRefusal.Error);
        var mixedLink = await link.ExecuteAsync(new(Staff, caseId, [before, validLink], null, "mixed-link"), CancellationToken.None);
        Assert.Equal(1, mixedLink.Linked);
        Assert.Equal(WhatsAppLinkMessageOutcome.Revoked, mixedLink.Messages.Single(item => item.MessageId == before).Outcome);
        Assert.Equal(WhatsAppLinkMessageOutcome.Linked, mixedLink.Messages.Single(item => item.MessageId == validLink).Outcome);
        var mixedMark = await mark.ExecuteAsync(new(Staff, [before, validMark], WhatsAppTriageDecision.NoCaseNeeded, null, "mixed-mark"), CancellationToken.None);
        Assert.Equal(WhatsAppMarkOutcome.Revoked, mixedMark.Single(item => item.MessageId == before).Outcome);
        Assert.Equal(WhatsAppMarkOutcome.Marked, mixedMark.Single(item => item.MessageId == validMark).Outcome);
        Assert.Single(await LinksOfAsync(database, "valid-link"));
        Assert.Equal("NoCaseNeeded", await database.ScalarAsync<string>($"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{validMark:D}'"));
        Assert.Empty(await LinksOfAsync(database, "revoke-before"));
        Assert.Equal("Undecided", await database.ScalarAsync<string>($"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{before:D}'"));
        var unlink = new UnlinkWhatsAppMessageFromCase(association, new FixedTimeProvider(At.AddHours(2)));
        await unlink.ExecuteAsync(new(Staff, caseId, after, "wrong Case", "after-revocation-unlink"), CancellationToken.None);
        Assert.NotNull(Assert.Single(await LinksOfAsync(database, "revoke-after")).UnlinkedAtUtc);
    }

    [Fact]
    public async Task ALinkAMarkAndTheRulesOwnLinkStandInOrderOnOneMessage()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var caseId = await SeedCaseAsync(database, 81, registration: "GH78 IJK");
        await ApplyAsync(database, Message("m-1", At, "m-1"), Message("m-2", At.AddMinutes(1), "m-2"), Message("m-3", At.AddMinutes(2), "m-3"));
        var ids = await Task.WhenAll(HeldNames.Select(name => MessageIdAsync(database, name)));
        var association = new EfWhatsAppCaseAssociationStore(Factory(database));
        var link = new LinkWhatsAppMessagesToCase(association, new FixedTimeProvider(At.AddHours(1)));
        var mark = new MarkWhatsAppMessagesNoCase(new EfWhatsAppTriageStore(Factory(database)), new FixedTimeProvider(At.AddHours(1)));
        var target = new WhatsAppAssociationTarget(caseId, [WhatsAppAssociationSignal.VehicleRegistration]);

        // A link in flight holds the message; a mark asked after it waits, reads the link and stands aside.
        var heldLink = await HoldAsync(database, ids[0], async (context, token) =>
        {
            context.AddRange(new WhatsAppMessageCaseLinkEntity
            {
                Id = Guid.NewGuid(), MessageId = ids[0], CaseId = caseId, LinkedByActor = Staff.SubjectId,
                LinkedAtUtc = At, LinkReason = "staff", OperationKey = "held-link"
            });
            await context.SaveChangesAsync(token);
        });
        var lateMark = mark.ExecuteAsync(
            new WhatsAppMarkNoCase(Staff, [ids[0]], WhatsAppTriageDecision.NoCaseNeeded, null, "late-mark", EligibleOnly: true,
                ExpectedVersions: new Dictionary<Guid, long> { [ids[0]] = 1 }),
            CancellationToken.None);
        await heldLink.CommitAsync();
        Assert.Equal(WhatsAppMarkOutcome.StandsLinked, Assert.Single(await lateMark).Outcome);
        Assert.Equal(
            "Undecided",
            await database.ScalarAsync<string>($"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{ids[0]:D}'"));

        // A mark in flight holds the message; a link and the rule's own link asked after it wait and step aside.
        var heldMark = await HoldAsync(database, ids[1], async (context, token) =>
        {
            var message = Assert.Single(await WhatsAppMessageEligibility.LockAsync(context, [ids[1]], track: true, token));
            message.Value.TriageDisposition = "NoCaseNeeded";
            message.Value.TriageDecidedByActor = Staff.SubjectId;
            await context.SaveChangesAsync(token);
        });
        var lateLink = link.ExecuteAsync(
            new WhatsAppManualCaseLink(Staff, caseId, [ids[1]], null, "late-link", EligibleOnly: true,
                ExpectedVersions: new Dictionary<Guid, long> { [ids[1]] = 1 }),
            CancellationToken.None);
        var lateRule = association.LinkAutomaticallyAsync(ids[1], target, At.AddHours(1), CancellationToken.None);
        await heldMark.CommitAsync();
        Assert.Equal(WhatsAppLinkMessageOutcome.Decided, Assert.Single((await lateLink).Messages).Outcome);
        Assert.False(await lateRule);

        // The rule's own link no longer links over a mark made since its evidence was read.
        var heldDecision = await HoldAsync(database, ids[2], async (context, token) =>
        {
            var message = Assert.Single(await WhatsAppMessageEligibility.LockAsync(context, [ids[2]], track: true, token));
            message.Value.TriageDisposition = "PrePegasusCase";
            await context.SaveChangesAsync(token);
        });
        var ruleAfterMark = association.LinkAutomaticallyAsync(ids[2], target, At.AddHours(1), CancellationToken.None);
        await heldDecision.CommitAsync();
        Assert.False(await ruleAfterMark);
        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                $"SELECT COUNT(*) FROM WhatsAppMessageCaseLinks WHERE MessageId IN ('{ids[0]:D}', '{ids[1]:D}', '{ids[2]:D}')"));
    }

    /// <summary>
    /// Opens a transaction that takes the message's row lock and holds it, runs
    /// the given work inside it, and commits when told, so a writer started in
    /// between waits on the row and then reads what the work left.
    /// </summary>
    private static async Task<IHeldMessage> HoldAsync(
        LocalDbTestDatabase database,
        Guid messageId,
        Func<PegasusDbContext, CancellationToken, Task> work)
    {
        var context = await database.CreateContextAsync();
        var transaction = await context.Database.BeginReadCommittedAsync(CancellationToken.None);
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = Task.Run(async () =>
        {
            await WhatsAppMessageEligibility.LockAsync(context, [messageId], track: true, CancellationToken.None);
            locked.SetResult();
            await work(context, CancellationToken.None);
        });
        await locked.Task;
        return new HeldMessage(context, transaction, holding);
    }

    private interface IHeldMessage
    {
        Task CommitAsync();
    }

    private sealed class HeldMessage(PegasusDbContext context, IDbContextTransaction transaction, Task holding) : IHeldMessage
    {
        public async Task CommitAsync()
        {
            await holding;
            await transaction.CommitAsync();
            await context.DisposeAsync();
        }
    }

    private static async Task AddMergedRecordAsync(LocalDbTestDatabase database, string providerMessageId, Guid caseId)
    {
        var receiptId = await AddReceiptAsync(database, await MessageIdAsync(database, providerMessageId));
        await AddRecordAsync(database, receiptId, caseId);
        await PointMessageAtReceiptAsync(database, providerMessageId, receiptId);
    }

    private static async Task<Guid> AddReceiptAsync(LocalDbTestDatabase database, Guid? firstMessageId = null)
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
            SourceChannel = "whatsapp",
            ExternalReceiptToken = WhatsAppBurstIntake.GroupToken(firstMessageId ?? id),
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
        return id;
    }

    /// <summary>
    /// The Vehicle images record a receipt originated: merged into
    /// <paramref name="mergedInto"/>, or still awaiting its Case when null.
    /// </summary>
    private static async Task<Guid> AddRecordAsync(LocalDbTestDatabase database, Guid receiptId, Guid? mergedInto)
    {
        await using var context = await database.CreateContextAsync();
        var id = Guid.NewGuid();
        context.ImageIntakes.Add(new ImageIntakeEntity
        {
            Id = id,
            OriginReceiptId = receiptId,
            SourceChannel = "whatsapp",
            ExternalReceiptToken = await context.IntakeReceipts.Where(item => item.Id == receiptId)
                .Select(item => item.ExternalReceiptToken).SingleAsync(),
            SourceHash = new string('s', 64),
            EvaluationRevisionId = Guid.NewGuid(),
            NormalizedVehicleRegistration = "ST34UVW",
            ImageIntakeReference = "ST34UVW-" + receiptId.ToString("N")[..6].ToUpperInvariant(),
            CreatedAtUtc = At,
            CreatedByActorKind = "SystemWorker",
            CreatedByActorSubjectId = "image-intake-automation",
            Reason = "Registered.",
            CreationOperationKey = $"image-intake-register:group:{receiptId:N}",
            RequestFingerprint = new string('a', 64),
            LifecycleState = mergedInto is null ? "awaiting_instruction" : "merged_into_instruction_case",
            LifecycleVersion = mergedInto is null ? 1 : 2,
            MergedIntoCaseId = mergedInto,
            MergedIntoCaseReference = mergedInto is null ? null : "QDOS310071"
        });
        await context.SaveChangesAsync();
        return id;
    }

    private static async Task AssociateAsync(LocalDbTestDatabase database, Guid receiptId, Guid caseId, bool active, bool staff = false)
    {
        await using var context = await database.CreateContextAsync();
        context.IntakeManualAssociations.Add(new IntakeManualAssociationEntity
        {
            IntakeReceiptId = receiptId,
            CaseId = caseId,
            IsActive = active,
            Version = 0,
            LinkedAtUtc = At,
            UnlinkedAtUtc = active ? null : At.AddMinutes(5),
            ActorKind = staff ? "Staff" : "SystemWorker",
            ActorSubjectId = staff ? Staff.SubjectId : "image-intake-automation",
            ActorRolesJson = "[]",
            Reason = staff ? "Linked by staff." : "Automatic association: the confirmed registration matches its Case unambiguously.",
            LastOperationKey = $"image-intake-associate:{receiptId:N}"
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// The intake behind a processed receipt, as the pipeline leaves it: a staged receipt, its evaluation and its
    /// work item; for a burst, its membership of the group (created with two members expected).
    /// </summary>
    private static async Task<Guid?> AddIntakeChainAsync(LocalDbTestDatabase database, Guid receiptId, string workState, Guid? group = null)
    {
        await using var context = await database.CreateContextAsync();
        var staged = Guid.NewGuid();
        context.AddRange(
            new IntakeStagedReceiptEntity
            {
                Id = staged, SourceFileName = "shot.jpg", MediaType = "image/jpeg", SourceLength = 3,
                SourceHash = new string('a', 64), SourceChannel = "whatsapp",
                ExternalReceiptToken = "wa-chain-" + receiptId.ToString("N"), ReceivedAtUtc = At,
                Actor = "whatsapp-burst", StorageKey = "wa/" + receiptId.ToString("N"), StagedAtUtc = At
            },
            new IntakeEvaluationEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = staged, ProcessedReceiptId = receiptId, Revision = 1, EvaluatedAtUtc = At
            },
            new IntakeWorkItemEntity
            {
                Id = Guid.NewGuid(), StagedReceiptId = staged, OperationKey = "wa-chain:" + receiptId.ToString("N"),
                State = workState, AttemptCount = 1, DueAtUtc = At, ProcessedReceiptId = receiptId
            });
        if (group is { } groupId)
        {
            context.IntakeSubmissionGroupMembers.Add(new IntakeSubmissionGroupMemberEntity
            {
                Id = Guid.NewGuid(), GroupId = groupId,
                Ordinal = await context.IntakeSubmissionGroupMembers.CountAsync(item => item.GroupId == groupId),
                StagedReceiptId = staged, SourceFileName = "shot.jpg", SourceHash = new string('a', 64), AddedAtUtc = At
            });
            if (!await context.IntakeSubmissionGroups.AnyAsync(item => item.Id == groupId))
            {
                context.IntakeSubmissionGroups.Add(new IntakeSubmissionGroupEntity
                {
                    Id = groupId, SourceChannel = "whatsapp", SubmissionToken = "wa-chain-" + groupId.ToString("N"),
                    ExpectedMemberCount = 2, Actor = "whatsapp-burst", ReceivedAtUtc = At, Version = 1
                });
            }
        }

        await context.SaveChangesAsync();
        return group;
    }

    private static Task PointMessageAtReceiptAsync(LocalDbTestDatabase database, string providerMessageId, Guid receiptId) =>
        database.ExecuteAsync(
            $"UPDATE RetainedWhatsAppMessages SET IntakeReceiptId = '{receiptId:D}' WHERE ProviderMessageId = N'{providerMessageId}'");

    private static WhatsAppMessageInput Hidden(string id, DateTimeOffset at, string? body) =>
        Message(id, at, body) with { ChatJid = HiddenChatJid };

    private static WhatsAppMessageInput Image(string id, DateTimeOffset at, string? body) =>
        new(
            id, null, ChatJid, false, Author, null, null, at, "image", null, null, false, body, null, null,
            "image/jpeg", 1000, null, false, null, null, null, null, null, null, null, null, null);

    private static void AssertCounts((int Linked, int AlreadyLinked) expected, WhatsAppLinkMessagesResult result)
    {
        Assert.Equal(expected.Linked, result.Linked);
        Assert.Equal(expected.AlreadyLinked, result.AlreadyLinked);
    }

    private static async Task<WhatsAppCaseLinkError> ErrorAsync(Func<Task> action) =>
        (await Assert.ThrowsAsync<WhatsAppCaseLinkException>(action)).Error;

    private sealed class MergeReads(bool loseFirstWrite = false, Func<Task>? beforeFirstLock = null) : DbCommandInterceptor
    {
        public int MessageReads { get; private set; }
        public int WindowSearches { get; private set; }
        public int BurstSearches { get; private set; }
        public int SearchesInTransaction { get; private set; }
        public int Locks { get; private set; }
        public IsolationLevel? LockIsolation { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var text = command.CommandText;
            if (text.Contains("[RetainedWhatsAppMessages] WITH (UPDLOCK, HOLDLOCK", StringComparison.Ordinal))
            {
                Assert.Contains("FORCESEEK", text, StringComparison.Ordinal);
                Locks++;
                LockIsolation = command.Transaction?.IsolationLevel;
                if (Locks == 1 && beforeFirstLock is not null)
                {
                    await beforeFirstLock();
                }
                if (loseFirstWrite && Locks == 1)
                {
                    throw new DbUpdateConcurrencyException("Lost the first merge race.");
                }
            }
            else if (beforeFirstLock is not null && Locks == 0
                && command.Transaction?.IsolationLevel == IsolationLevel.Serializable)
            {
                Assert.Fail("The merge took another serializable read before locking the chat.");
            }
            else if (text.Contains("[RetainedWhatsAppMessages]", StringComparison.Ordinal))
            {
                MessageReads++;
                if (command.Transaction is not null)
                {
                    SearchesInTransaction++;
                }
                if (text.Contains("[ImageIntakes]", StringComparison.Ordinal))
                {
                    WindowSearches++;
                    Assert.Contains("[CreatedAtUtc] >=", text, StringComparison.Ordinal);
                }
                if (text.Contains("[MediaBurstKey]", StringComparison.Ordinal))
                {
                    BurstSearches++;
                }
            }
            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static PooledDbContextFactory<PegasusDbContext> Factory(
        LocalDbTestDatabase database, DbCommandInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(database.ConnectionString);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }
        return new(builder.Options);
    }

    private static AssociateRetainedWhatsAppWithCase SweepOf(LocalDbTestDatabase database) =>
        new(
            new EfWhatsAppCaseAssociationStore(Factory(database)),
            new WhatsAppAssociationSweepCursor(),
            new FixedTimeProvider(At));

    private static Task ApplyAsync(LocalDbTestDatabase database, params WhatsAppMessageInput[] messages) =>
        ApplyAtAsync(database, At, messages);

    private static async Task ApplyAtAsync(
        LocalDbTestDatabase database,
        DateTimeOffset retainedAt,
        params WhatsAppMessageInput[] messages) =>
        await new EfWhatsAppStore(Factory(database)).ApplyBatchAsync("default",
            new(
                Guid.NewGuid(), false, retainedAt,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, retainedAt, 1),
                null,
                [new WhatsAppChatInput(ChatJid, "A garage", false, null, null, null, null, null, false, retainedAt, 0, 0, null, false, false),
                    new WhatsAppChatInput(HiddenChatJid, "Private line", false, null, null, null, null, null, false, retainedAt, 0, 0, null, false, false)],
                null,
                messages,
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            retainedAt,
            CancellationToken.None);

    private static WhatsAppMessageInput Message(string id, DateTimeOffset at, string? body) =>
        new(
            id, null, ChatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static Task<Guid> MessageIdAsync(LocalDbTestDatabase database, string providerMessageId) =>
        database.ScalarAsync<Guid>($"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task<List<WhatsAppMessageCaseLinkEntity>> LinksOfAsync(
        LocalDbTestDatabase database, string providerMessageId)
    {
        await using var context = await database.CreateContextAsync();
        return await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                where message.ProviderMessageId == providerMessageId
                orderby link.LinkedAtUtc
                select link)
            .AsNoTracking()
            .ToListAsync();
    }

    /// <summary>
    /// A QDOS Case with an open workflow (or, with <paramref name="linkable"/>
    /// false, none, so it takes no link), optionally carrying a registration
    /// and a claim reference.
    /// </summary>
    private static async Task<Guid> SeedCaseAsync(
        LocalDbTestDatabase database,
        int sequence,
        string? registration = null,
        string? claimToken = null,
        bool linkable = true)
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
        if (linkable)
        {
            context.AddRange(
                new CaseWorkflowEntity { CaseId = id, State = "NotReady", Version = 0, ConcurrencyToken = Guid.NewGuid() },
                new CaseDataSnapshotEntity
                {
                    WorkId = id, CompletenessPolicyKey = "case_completeness", CompletenessPolicyVersion = 1,
                    CompletenessPolicySatisfied = false, AcceptedAtUtc = At
                },
                new CaseMatchIndexEntity
                {
                    CaseId = id, PrincipalCode = "QDOS", DurableClaimToken = claimToken,
                    MatchPolicyKey = "principal_case_match", MatchPolicyVersion = 1, UpdatedAtUtc = At
                });
            if (registration is not null)
            {
                context.Add(new CaseDataFieldEntity
                {
                    WorkId = id, FieldName = CaseDataFieldNames.VehicleRegistration, ValueKind = CaseDataCodes.Confirmed,
                    ValueType = CaseDataCodes.Text, Value = registration, SourceKind = "intake_evidence",
                    SourceIdentity = "registration", SourceLabel = "WhatsApp association fixture",
                    PolicyKey = "whatsapp-association-fixture", PolicyVersion = 1,
                    ConfirmedByActor = "staff", ConfirmedAtUtc = At
                });
            }
        }

        await context.SaveChangesAsync();
        return id;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
