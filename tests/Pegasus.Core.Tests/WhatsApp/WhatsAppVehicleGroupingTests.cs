using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// Pictures go with the registration their sender typed nearest to them, before
/// or after; with none typed they keep the time-and-album grouping.
/// </summary>
public sealed class WhatsAppVehicleGroupingTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid ChatId = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid OtherChatId = new("00000000-0000-0000-0000-0000000000c2");
    private static readonly Guid CaseA = new("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid CaseB = new("00000000-0000-0000-0000-00000000000b");
    private const string Sender = "author:sam";

    [Fact]
    public void ElevenSevenAndElevenPicturesTypedForThreeVehiclesSplitIntoThreeSets()
    {
        var pictures = new List<WhatsAppGroupingPicture>();
        pictures.AddRange(Enumerable.Range(0, 11).Select(index => Picture(index, 10 * index)));
        pictures.AddRange(Enumerable.Range(11, 7).Select(index => Picture(index, 600 + (10 * (index - 11)))));
        pictures.AddRange(Enumerable.Range(18, 11).Select(index => Picture(index, 1200 + (10 * (index - 18)))));
        WhatsAppTypedMessage[] typed =
        [
            Typed(0, "AB12CDE"),
            Typed(630, "EF34GHI"),
            Typed(1250, "JK56LMN")
        ];

        var sets = WhatsAppVehicleGrouping.Split(pictures, typed);

        Assert.Equal([11, 7, 11], sets.Select(set => set.Pictures.Count).ToArray());
        Assert.Equal(["AB12CDE", "EF34GHI", "JK56LMN"], sets.Select(set => set.TypedRegistration!).ToArray());
    }

    [Fact]
    public void TheFourteenDecemberRunsTypedAtTheirLastPictureSplitIntoThreeSets()
    {
        var pictures = new List<WhatsAppGroupingPicture>();
        (string Registration, int Start, int Count)[] vehicles =
        [
            ("AB12CDE", 0, 11),
            ("EF34GHI", 22, 7),
            ("JK56LMN", 93, 11)
        ];
        var typed = new List<WhatsAppTypedMessage>();
        var number = 0;
        foreach (var (registration, start, count) in vehicles)
        {
            pictures.AddRange(Enumerable.Range(0, count).Select(index =>
                Picture(number++, start + ((index * 2) / (count - 1)))));
            typed.Add(Typed(start + 2, registration));
        }

        var sets = WhatsAppVehicleGrouping.Split(pictures, typed);

        Assert.Collection(
            sets,
            set =>
            {
                Assert.Equal(11, set.Pictures.Count);
                Assert.Equal("AB12CDE", set.TypedRegistration);
            },
            set =>
            {
                Assert.Equal(7, set.Pictures.Count);
                Assert.Equal("EF34GHI", set.TypedRegistration);
            },
            set =>
            {
                Assert.Equal(11, set.Pictures.Count);
                Assert.Equal("JK56LMN", set.TypedRegistration);
            });
    }

    [Fact]
    public void ARegistrationTypedAfterThePicturesGroupsThemAsOneTypedBeforeWould()
    {
        var sets = WhatsAppVehicleGrouping.Split(
            [Picture(0, 0), Picture(1, 20)], [Typed(300, "AB12CDE")]);

        var only = Assert.Single(sets);
        Assert.Equal("AB12CDE", only.TypedRegistration);
        Assert.Equal(2, only.Pictures.Count);
    }

    [Fact]
    public void ThePicturesOwnCaptionIsNearestOfAll()
    {
        var picture = Picture(0, 100);

        var typed = WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(101, "EF34GHI"), Typed(100, "AB12CDE")]);

        Assert.Equal("AB12CDE", typed);
    }

    [Fact]
    public void TwoPicturesSentTogetherEachKeepTheirOwnCaption()
    {
        var first = Picture(0, 100);
        var second = Picture(1, 100);
        WhatsAppTypedMessage[] captions =
        [
            Typed(100, "AB12CDE") with { MessageId = first.MessageId },
            Typed(100, "EF34GHI") with { MessageId = second.MessageId }
        ];

        Assert.Equal("AB12CDE", WhatsAppVehicleGrouping.TypedRegistrationFor(first, captions));
        Assert.Equal("EF34GHI", WhatsAppVehicleGrouping.TypedRegistrationFor(second, captions));
    }

    [Fact]
    public void APicturesOwnCaptionBeatsAnotherMessageSentAtTheSameMoment()
    {
        var picture = Picture(0, 100);

        var typed = WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture,
            [Typed(100, "EF34GHI") with { MessageId = Guid.NewGuid() }, Typed(100, "AB12CDE") with { MessageId = picture.MessageId }]);

        Assert.Equal("AB12CDE", typed);
    }

    [Fact]
    public void APicturesCaptionNamingTwoRegistrationsLeavesTheNearestMessageToDecide()
    {
        var picture = Picture(0, 100);

        var typed = WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture,
            [Typed(100, "AB12CDE", "EF34GHI") with { MessageId = picture.MessageId }, Typed(130, "JK56LMN")]);

        Assert.Equal("JK56LMN", typed);
    }

    [Fact]
    public void AMessageNamingTwoRegistrationsIsIgnoredAndTheNextNearestCounts()
    {
        var picture = Picture(0, 100);

        var typed = WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(100, "AB12CDE", "EF34GHI"), Typed(160, "JK56LMN")]);

        Assert.Equal("JK56LMN", typed);
    }

    [Fact]
    public void TwoDifferentRegistrationsExactlyAsNearLeaveThePictureUntyped()
    {
        var picture = Picture(0, 100);

        Assert.Null(WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(40, "AB12CDE"), Typed(160, "EF34GHI")]));
        Assert.Equal("AB12CDE", WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(40, "AB12CDE"), Typed(160, "AB12CDE")]));
    }

    [Fact]
    public void ARegistrationFifteenMinutesAwayCountsAndOneSecondMoreDoesNot()
    {
        var picture = Picture(0, 1000);

        Assert.Equal("AB12CDE", WhatsAppVehicleGrouping.TypedRegistrationFor(picture, [Typed(100, "AB12CDE")]));
        Assert.Equal("AB12CDE", WhatsAppVehicleGrouping.TypedRegistrationFor(picture, [Typed(1900, "AB12CDE")]));
        Assert.Null(WhatsAppVehicleGrouping.TypedRegistrationFor(picture, [Typed(99, "AB12CDE")]));
        Assert.Null(WhatsAppVehicleGrouping.TypedRegistrationFor(picture, [Typed(1901, "AB12CDE")]));
    }

    [Fact]
    public void AnotherSendersOrAnotherChatsRegistrationIsNotTyped()
    {
        var picture = Picture(0, 100);

        Assert.Null(WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(100, "AB12CDE") with { SenderKey = "author:pat" }]));
        Assert.Null(WhatsAppVehicleGrouping.TypedRegistrationFor(
            picture, [Typed(100, "AB12CDE") with { ChatId = OtherChatId }]));
    }

    [Fact]
    public void PicturesTypedForTheSameVehicleStayOneSetHoweverFarApartAndADifferentRegistrationStartsANewOne()
    {
        var sets = WhatsAppVehicleGrouping.Split(
            [Picture(0, 0), Picture(1, 600), Picture(2, 1200), Picture(3, 1210)],
            [Typed(0, "AB12CDE"), Typed(600, "AB12CDE"), Typed(1200, "EF34GHI")]);

        Assert.Equal([2, 2], sets.Select(set => set.Pictures.Count).ToArray());
        Assert.Equal(["AB12CDE", "EF34GHI"], sets.Select(set => set.TypedRegistration!).ToArray());
    }

    [Fact]
    public void PicturesWithNoTypedRegistrationKeepTheGapAndAlbumRule()
    {
        var sets = WhatsAppVehicleGrouping.Split(
            [
                Picture(0, 0),
                Picture(1, 75),
                Picture(2, 151),
                Picture(3, 5000, album: "a"),
                Picture(4, 9000, album: "a")
            ],
            []);

        Assert.Equal([2, 1, 2], sets.Select(set => set.Pictures.Count).ToArray());
        Assert.All(sets, set => Assert.Null(set.TypedRegistration));
    }

    [Fact]
    public void ASenderlessGroupPictureNeverJoinsAnotherAndOneSendersSetsAreNotAnothers()
    {
        var sets = WhatsAppVehicleGrouping.Split(
            [
                Picture(0, 0) with { SenderKey = "message:one" },
                Picture(1, 5) with { SenderKey = "message:two" },
                Picture(2, 10) with { SenderKey = "author:pat" },
                Picture(3, 15),
                Picture(4, 20) with { SenderKey = "author:pat" }
            ],
            []);

        Assert.Equal([1, 1, 2, 1], sets.Select(set => set.Pictures.Count).ToArray());
    }

    [Fact]
    public void ASetIsNotCutByItsNumberOfPictures()
    {
        var pictures = Enumerable.Range(0, 60).Select(index => Picture(index, index)).ToList();

        var typed = WhatsAppVehicleGrouping.Split(pictures, [Typed(0, "AB12CDE")]);
        var untyped = WhatsAppVehicleGrouping.Split(pictures, []);

        Assert.Equal([60], typed.Select(set => set.Pictures.Count).ToArray());
        Assert.Equal("AB12CDE", Assert.Single(typed).TypedRegistration);
        Assert.Equal([60], untyped.Select(set => set.Pictures.Count).ToArray());
    }

    [Fact]
    public void ACaseEveryPictureWasLinkedToByStaffNeverGivesWayToATypedRegistration()
    {
        var ids = Ids(2);
        var destination = WhatsAppVehicleGrouping.DestinationOf(
            "EF34GHI",
            ids,
            Links(ids, CaseA),
            Links(ids, CaseA),
            new Dictionary<Guid, string?> { [CaseA] = "AB12CDE" });

        Assert.Equal(new WhatsAppSetDestination(CaseA, null), destination);
    }

    [Fact]
    public void ASystemLinkToAnotherVehiclesCaseIsIgnoredSoTheTypedRegistrationRoutesTheSet()
    {
        var ids = Ids(2);
        var registrations = new Dictionary<Guid, string?> { [CaseA] = "AB12CDE", [CaseB] = null };

        Assert.Equal(
            new WhatsAppSetDestination(null, "EF34GHI"),
            WhatsAppVehicleGrouping.DestinationOf("EF34GHI", ids, Links(ids, CaseA), null, registrations));
        Assert.Equal(
            new WhatsAppSetDestination(null, "EF34GHI"),
            WhatsAppVehicleGrouping.DestinationOf("EF34GHI", ids, Links(ids, CaseB), null, registrations));
    }

    [Fact]
    public void ASystemLinkToTheCaseThatCarriesTheTypedRegistrationStillFilesTheSetThere()
    {
        var ids = Ids(2);

        var destination = WhatsAppVehicleGrouping.DestinationOf(
            "AB12CDE", ids, Links(ids, CaseA), null, new Dictionary<Guid, string?> { [CaseA] = "AB12CDE" });

        Assert.Equal(new WhatsAppSetDestination(CaseA, null), destination);
    }

    [Fact]
    public void WithNoTypedRegistrationOnlyAStaffOrAutomationLinkFilesTheSet()
    {
        var ids = Ids(2);

        Assert.Null(WhatsAppVehicleGrouping.DestinationOf(null, ids, Links(ids, CaseA), null, null).DeclaredCaseId);
        Assert.Null(WhatsAppVehicleGrouping.DestinationOf(
            null, ids, Links(ids, CaseA), Links(ids[..1], CaseA), null).DeclaredCaseId);
        Assert.Equal(
            CaseA,
            WhatsAppVehicleGrouping.DestinationOf(null, ids, Links(ids, CaseA), Links(ids, CaseA), null).DeclaredCaseId);
    }

    [Fact]
    public void AStaffLinkOnlySomePicturesCarryDoesNotDeclareTheSet()
    {
        var ids = Ids(2);

        var destination = WhatsAppVehicleGrouping.DestinationOf(
            "EF34GHI",
            ids,
            Links(ids, CaseA),
            Links(ids[..1], CaseA),
            new Dictionary<Guid, string?> { [CaseA] = "AB12CDE" });

        Assert.Equal(new WhatsAppSetDestination(null, "EF34GHI"), destination);
    }

    private static Guid[] Ids(int count) =>
        [.. Enumerable.Range(1, count).Select(index => new Guid($"00000000-0000-0000-0000-0000000001{index:00}"))];

    private static Dictionary<Guid, IReadOnlyList<Guid>> Links(IEnumerable<Guid> ids, Guid caseId) =>
        ids.ToDictionary(id => id, _ => (IReadOnlyList<Guid>)[caseId]);

    private static WhatsAppGroupingPicture Picture(int number, int seconds, string? album = null) =>
        new(new Guid($"00000000-0000-0000-0000-0000000002{number:00}"), ChatId, Sender, album, At.AddSeconds(seconds));

    private static WhatsAppTypedMessage Typed(int seconds, params string[] registrations) =>
        new(ChatId, Sender, At.AddSeconds(seconds), registrations);
}
