using Pegasus.Core.ImageIntake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

/// <summary>
/// A run of pictures with no typed registration and no staff link is cut by the
/// plates its pictures read: consecutive pictures of one vehicle go together.
/// </summary>
public sealed class WhatsAppPlateSplitTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConsecutivePicturesOfTwoVehiclesAreTwoSets()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(10, "AB12CDE"), Seen(20, "EF34GHI"), Seen(30, "EF34GHI"));

        Assert.Equal([[0, 1], [2, 3]], Cut(run));
    }

    [Fact]
    public void APictureWithNoPlateGoesWithTheNearestPlatedPicture()
    {
        Assert.Equal([[0], [1, 2]], Cut(Run(Seen(0, "AB12CDE"), None(10), Seen(11, "EF34GHI"))));
        Assert.Equal([[0, 1], [2]], Cut(Run(Seen(0, "AB12CDE"), None(1), Seen(11, "EF34GHI"))));
    }

    [Fact]
    public void APictureExactlyAsNearTwoVehiclesGoesWithTheEarlierOne()
    {
        Assert.Equal([[0, 1], [2]], Cut(Run(Seen(0, "AB12CDE"), None(10), Seen(20, "EF34GHI"))));
    }

    [Fact]
    public void APictureBeforeTheFirstPlateGoesWithIt()
    {
        Assert.Equal([[0, 1], [2]], Cut(Run(None(0), Seen(10, "AB12CDE"), Seen(20, "EF34GHI"))));
    }

    [Fact]
    public void TheSameVehicleSeenAgainAfterAnotherStartsANewSet()
    {
        Assert.Equal(
            [[0], [1], [2]],
            Cut(Run(Seen(0, "AB12CDE"), Seen(10, "EF34GHI"), Seen(20, "AB12CDE"))));
    }

    [Fact]
    public void NoPlateOrOneVehicleKeepsTheRunWhole()
    {
        Assert.Equal([[0, 1, 2]], Cut(Run(None(0), None(10), None(20))));
        Assert.Equal([[0, 1, 2]], Cut(Run(Seen(0, "AB12CDE"), None(10), Seen(20, "AB12CDE"))));
    }

    [Fact]
    public void ATruncatedReadIsTheSameVehicleAsTheLongerOne()
    {
        Assert.Equal(
            [[0, 1], [2]],
            Cut(Run(Seen(0, "AK24UYD"), Seen(10, "AK24"), Seen(20, "EF34GHI"))));
    }

    [Theory]
    [InlineData(VrmRecognitionOutcomeKind.TechnicalFailure)]
    [InlineData(VrmRecognitionOutcomeKind.Unavailable)]
    public void AFailedReadOnAnyPictureKeepsTheRunWholeSoTheGroupReportsIt(VrmRecognitionOutcomeKind outcome)
    {
        var failed = Read(null, null, outcome);
        var run = Run(Seen(0, "AB12CDE"), (At.AddSeconds(10), failed), Seen(20, "EF34GHI"));

        Assert.Equal([[0, 1, 2]], Cut(run));
    }

    [Fact]
    public void AnUnsureReadSplitsOnlyWhenTheChatsLinkedCasesConfirmIt()
    {
        var run = Run(Seen(0, "AB12CDE", 0.70), Seen(10, "EF34GHI", 0.70));
        var unsure = WhatsAppVehicleGrouping.SplitByPlates(run, null);
        var confirmed = WhatsAppVehicleGrouping.SplitByPlates(run, ["AB12CDE", "EF34GHI"]);

        Assert.Single(unsure);
        Assert.Equal(2, confirmed.Count);
    }

    [Fact]
    public void AnAlbumOfTwentyFourWithTwoPlatesStaysWholeAndRoutesToUnidentified()
    {
        var pictures = Enumerable.Range(0, 24).Select(index => new WhatsAppPlatedPicture(
            Guid.NewGuid(), At.AddSeconds(index / 8), index switch
            {
                0 => Read("AB12CDE", 0.95, VrmRecognitionOutcomeKind.Suggested),
                11 or 16 or 20 => Read("EF34GHI", 0.84, VrmRecognitionOutcomeKind.Suggested),
                _ => Read(null, null, VrmRecognitionOutcomeKind.NoReadableResult)
            }) { AlbumKey = "album-1" }).ToArray();

        var set = Assert.Single(WhatsAppVehicleGrouping.SplitByPlates(pictures, null));
        Assert.Equal(pictures.Select(item => item.MessageId), set);
        var members = pictures.Select(item => new ImageIntakeGroupMemberRecognition(
            item.MessageId, true, item.Read.Outcome, item.Read.Registration, item.Read.Confidence)).ToArray();
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(members, members.Length);
        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void TwoAlbumsForDifferentVehiclesAreSeparateEvenWhenInterleaved()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(0, "EF34GHI"), None(1), None(1));
        run[0] = run[0] with { AlbumKey = "album-a" };
        run[1] = run[1] with { AlbumKey = "album-b" };
        run[2] = run[2] with { AlbumKey = "album-a" };
        run[3] = run[3] with { AlbumKey = "album-b" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Collection(group, item => Assert.Equal(1, item), item => Assert.Equal(3, item)));
    }

    [Fact]
    public void ALaterAlbumWithOnlyDifferentUnsureReadsStartsASeparateUnidentifiedSet()
    {
        var run = Run([.. Enumerable.Range(0, 20).Select(index => index switch
        {
            0 => Seen(0, "WU19VRL", 0.89),
            11 => Seen(31, "LX671WC", 0.55),
            12 => Seen(31, "LX671WW", 0.72),
            < 11 => None(index / 4),
            _ => None(31)
        })]);
        for (var index = 0; index < run.Length; index++)
            run[index] = run[index] with { AlbumKey = index < 11 ? "first" : "second" };

        var sets = Cut(run);
        Assert.Equal(2, sets.Length);
        Assert.Equal(Enumerable.Range(0, 11), sets[0]);
        Assert.Equal(Enumerable.Range(11, 9), sets[1]);
        ImageIntakeGroupRoutingResult Route(int[] set)
        {
            var members = set.Select(index => new ImageIntakeGroupMemberRecognition(
                run[index].MessageId, true, run[index].Read.Outcome, run[index].Read.Registration, run[index].Read.Confidence)).ToArray();
            return ImageIntakeGroupRoutingPolicy.Evaluate(members, members.Length);
        }
        var first = Route(sets[0]);
        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, first.Decision);
        Assert.Equal("WU19VRL", first.NormalizedRegistration);
        var second = Route(sets[1]);
        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, second.Decision);
        Assert.Equal("group_no_accepted_vrm", second.ReasonCode);
    }

    [Fact]
    public void TwoAlbumsWithoutPlateReadsStayTogether()
    {
        var run = Run(None(0), None(1), None(30), None(31));
        for (var index = 0; index < run.Length; index++)
            run[index] = run[index] with { AlbumKey = index < 2 ? "first" : "second" };

        Assert.Equal(Enumerable.Range(0, 4), Assert.Single(Cut(run)));
    }

    [Fact]
    public void LoosePicturesAfterAnAlbumKeepTheExistingGrouping()
    {
        var run = Run(Seen(0, "S40SBH"), None(1), None(74), Seen(148, "S4OSBH", 0.72));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "first" };

        var chat = Guid.NewGuid();
        var pictures = run.Select(item => new WhatsAppGroupingPicture(
            item.MessageId, chat, "sender", item.AlbumKey, item.TimestampUtc)).ToArray();
        Assert.Equal(4, Assert.Single(WhatsAppVehicleGrouping.Split(pictures, [])).Pictures.Count);
        Assert.Equal(Enumerable.Range(0, 4), Assert.Single(Cut(run)));
    }

    [Fact]
    public void LoosePicturesWithOneUnsureMisreadStayTogether()
    {
        var run = Run([.. Enumerable.Range(0, 17).Select(index => index switch
        {
            0 => Seen(index, "WU19VRL"),
            8 => Seen(index, "LX671WW", 0.72),
            _ => None(index)
        })]);

        Assert.Equal(Enumerable.Range(0, 17), Assert.Single(Cut(run)));
    }

    [Fact]
    public void ALaterAlbumWithAMatchingTruncatedReadStaysWithTheSet()
    {
        var run = Run(Seen(0, "WU19VRL"), None(1), Seen(30, "WU19VR", 0.55), None(31));
        for (var index = 0; index < run.Length; index++)
            run[index] = run[index] with { AlbumKey = index < 2 ? "first" : "second" };

        Assert.Equal(Enumerable.Range(0, 4), Assert.Single(Cut(run)));
    }

    [Fact]
    public void AnAlbumWhoseUnsureReadMatchesTheOpenSetStaysWithItThoughTheNextVehicleIsNearer()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(40, "AB12CDE", 0.55), None(41), Seen(50, "EF34GHI"));
        run[1] = run[1] with { AlbumKey = "unsure" };
        run[2] = run[2] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group,
                item => Assert.Equal(0, item), item => Assert.Equal(1, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(3, Assert.Single(group)));
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(20, true)]
    public void ALoosePictureBetweenAcceptedAlbumsKeepsItsNearestVehicle(int secondTime, bool tie)
    {
        var run = Run(Seen(0, "AB12CDE"), None(10), Seen(secondTime, "EF34GHI"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[2] = run[2] with { AlbumKey = "second" };

        var sets = Cut(run);
        Assert.Equal(2, sets.Length);
        Assert.Equal(Enumerable.Range(0, tie ? 2 : 1), sets[0]);
        Assert.Equal(Enumerable.Range(tie ? 2 : 1, tie ? 1 : 2), sets[1]);
    }

    [Fact]
    public void ADifferentUnsureAlbumIsCutFromTheLastAcceptedVehicle()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(10, "EF34GHI"), Seen(11, "LX671WW", 0.72));
        run[2] = run[2] with { AlbumKey = "later" };

        var sets = Cut(run);
        Assert.Equal(3, sets.Length);
        for (var index = 0; index < sets.Length; index++)
            Assert.Equal(index, Assert.Single(sets[index]));
    }

    [Fact]
    public void AConflictingAlbumDoesNotHideACleanLaterVehiclesBoundary()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(1, "EF34GHI"), Seen(10, "JK56LMN"), Seen(11, "LX671WW", 0.72));
        run[0] = run[0] with { AlbumKey = "conflict" };
        run[1] = run[1] with { AlbumKey = "conflict" };
        run[3] = run[3] with { AlbumKey = "later" };

        var sets = Cut(run);
        Assert.Equal(3, sets.Length);
        Assert.Equal(Enumerable.Range(0, 2), sets[0]);
        Assert.Equal(2, Assert.Single(sets[1]));
        Assert.Equal(3, Assert.Single(sets[2]));
    }

    [Fact]
    public void AcceptedTruncatedAndFullReadsKeepTheExistingSingleVehicleCut()
    {
        var run = Run(Seen(0, "WU19VR"), Seen(30, "WU19VRL"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "second" };

        Assert.Equal(Enumerable.Range(0, 2), Assert.Single(Cut(run)));
    }

    [Fact]
    public void AcceptedInsertedMarkKeepsTheExistingSeparateVehicleCut()
    {
        var run = Run(Seen(0, "PK20YHR"), Seen(30, "PK201YHR"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "second" };

        var sets = Cut(run);
        Assert.Equal(2, sets.Length);
        Assert.Equal(0, Assert.Single(sets[0]));
        Assert.Equal(1, Assert.Single(sets[1]));
    }

    [Fact]
    public void ALinkedCaseCanConfirmTheOpenSetBeforeADifferentUnsureAlbum()
    {
        var run = Run(Seen(0, "WU19VR", 0.55), Seen(30, "LX671WW", 0.72));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "second" };
        string[] linked = ["WU19VRL"];

        var sets = Cut(run, linked);
        Assert.Equal(2, sets.Length);
        Assert.Equal(0, Assert.Single(sets[0]));
        Assert.Equal(1, Assert.Single(sets[1]));
    }

    [Fact]
    public void AFirstAcceptedAlbumCanJoinASetWithoutAnAcceptedPlate()
    {
        var run = Run(None(0), Seen(30, "WU19VRL"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "second" };

        Assert.Equal(Enumerable.Range(0, 2), Assert.Single(Cut(run)));
    }

    [Fact]
    public void AnInterleavedUnsureAlbumStaysWholeAndSeparates()
    {
        var run = Run(Seen(0, "WU19VRL"), Seen(0, "LX671WW", 0.72), None(1), None(1));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "second" };
        run[2] = run[2] with { AlbumKey = "first" };
        run[3] = run[3] with { AlbumKey = "second" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Collection(group, item => Assert.Equal(1, item), item => Assert.Equal(3, item)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReturnToTheAcceptedVehicleRejoinsAcrossTheUnsureAlbum(bool laterIsAlbum)
    {
        var run = Run(Seen(0, "WU19VRL", 0.89), Seen(30, "LX671WW", 0.72), Seen(105, "WU19VRL", 0.89));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };
        if (laterIsAlbum) run[2] = run[2] with { AlbumKey = "later" };
        var chat = Guid.NewGuid();
        var pictures = run.Select(item => new WhatsAppGroupingPicture(
            item.MessageId, chat, "sender", item.AlbumKey, item.TimestampUtc)).ToArray();

        Assert.Equal(3, Assert.Single(WhatsAppVehicleGrouping.Split(pictures, [])).Pictures.Count);
        var sets = Cut(run);
        Assert.Collection(sets,
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(1, Assert.Single(group)));
        var member = new ImageIntakeGroupMemberRecognition(run[1].MessageId, true,
            run[1].Read.Outcome, run[1].Read.Registration, run[1].Read.Confidence);
        var routing = ImageIntakeGroupRoutingPolicy.Evaluate([member], 1);
        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, routing.Decision);
        Assert.Equal("group_no_accepted_vrm", routing.ReasonCode);
    }

    [Fact]
    public void TheSeventyFiveSecondGapUsesTheLastPictureOfTheEarlierGroupedBurst()
    {
        var chat = Guid.NewGuid();
        var first = new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", "first", At);
        var unsure = new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", "unsure", At.AddSeconds(30));
        var atLimit = new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", null, At.AddSeconds(105));
        var beyondLimit = atLimit with { MessageId = Guid.NewGuid(), TimestampUtc = At.AddSeconds(106) };
        WhatsAppGroupingPicture[] within = [first, unsure, atLimit];
        WhatsAppGroupingPicture[] beyond = [first, unsure, beyondLimit];

        Assert.Equal(3, Assert.Single(WhatsAppVehicleGrouping.Split(within, [])).Pictures.Count);
        Assert.Equal(2, WhatsAppVehicleGrouping.Split(beyond, []).Count);
    }

    [Fact]
    public void AReturnWithTheFullAcceptedPlateCanRejoinTheEarlierTruncatedPlate()
    {
        var run = Run(Seen(0, "WU19VR", 0.89), Seen(1, "LX671WW", 0.72), Seen(2, "WU19VRL", 0.89));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(1, Assert.Single(group)));
    }

    [Fact]
    public void RepeatedUnsureAlbumsReturnToTheSameAcceptedSet()
    {
        var run = Run(Seen(0, "WU19VRL", 0.89), Seen(10, "LX671WW", 0.72),
            Seen(20, "WU19VRL", 0.89), Seen(30, "ZZ55ZZZ", 0.72), Seen(40, "WU19VRL", 0.89));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure-one" };
        run[3] = run[3] with { AlbumKey = "unsure-two" };

        var sets = Cut(run);
        Assert.Collection(sets,
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item), item => Assert.Equal(4, item)),
            group => Assert.Equal(1, Assert.Single(group)),
            group => Assert.Equal(3, Assert.Single(group)));
        foreach (var index in new[] { 1, 3 })
        {
            var read = run[index];
            var member = new ImageIntakeGroupMemberRecognition(read.MessageId, true,
                read.Read.Outcome, read.Read.Registration, read.Read.Confidence);
            var routing = ImageIntakeGroupRoutingPolicy.Evaluate([member], 1);
            Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, routing.Decision);
            Assert.Equal("group_no_accepted_vrm", routing.ReasonCode);
        }
    }

    [Theory]
    [InlineData("AK24", "AK24UYD")]
    [InlineData("AK24UYD", "AK24")]
    public void AReturnUsingTheExistingAcceptedTruncationRuleRejoins(string first, string later)
    {
        var run = Run(Seen(0, first, 0.95), Seen(1, "LX671WW", 0.72), Seen(2, later, 0.95));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(1, Assert.Single(group)));
    }

    [Fact]
    public void ALaterReturnRejoinsAcrossTwoUnsureAlbums()
    {
        var run = Run(Seen(0, "WU19VRL", 0.89), Seen(10, "LX671WW", 0.72),
            Seen(20, "LX671WC", 0.55), Seen(30, "WU19VRL", 0.89));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure-one" };
        run[2] = run[2] with { AlbumKey = "unsure-two" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(3, item)),
            group => Assert.Collection(group, item => Assert.Equal(1, item), item => Assert.Equal(2, item)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnacceptedLoosePictureFollowsTheNearestAcceptedReadAcrossAnUnsureAlbum(bool unsure)
    {
        var loose = unsure ? Seen(20, "ZZ55ZZZ", 0.72) : None(20);
        var run = Run(Seen(0, "WU19VRL", 0.89), Seen(10, "LX671WW", 0.72), loose, Seen(30, "WU19VRL", 0.89));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item), item => Assert.Equal(3, item)),
            group => Assert.Equal(1, Assert.Single(group)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnacceptedLoosePictureGoesToANearerDifferentAcceptedVehicle(bool unsure)
    {
        var loose = unsure ? Seen(9, "YY44YYY", 0.72) : None(9);
        var run = Run(Seen(0, "AB12CDE"), Seen(1, "ZZ55ZZZ", 0.72), loose, Seen(10, "EF34GHI"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Equal(0, Assert.Single(group)),
            group => Assert.Equal(1, Assert.Single(group)),
            group => Assert.Collection(group, item => Assert.Equal(2, item), item => Assert.Equal(3, item)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnacceptedLoosePictureTiedBetweenAcceptedVehiclesGoesToTheEarlierOne(bool unsure)
    {
        var loose = unsure ? Seen(5, "YY44YYY", 0.72) : None(5);
        var run = Run(Seen(0, "AB12CDE"), Seen(1, "ZZ55ZZZ", 0.72), loose, Seen(10, "EF34GHI"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        Assert.Collection(Cut(run),
            group => Assert.Collection(group, item => Assert.Equal(0, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(1, Assert.Single(group)),
            group => Assert.Equal(3, Assert.Single(group)));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(25)]
    [InlineData(40)]
    [InlineData(49)]
    public void ASecondUnsureAlbumStaysWithTheFirstRegardlessOfTheNextVehiclesDistance(int secondAt)
    {
        var run = Run(Seen(0, "AB12CDE", 0.95), Seen(20, "LX671WW", 0.72),
            Seen(secondAt, "LX671WC", 0.55), Seen(50, "EF34GHI", 0.95));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure-one" };
        run[2] = run[2] with { AlbumKey = "unsure-two" };
        run[3] = run[3] with { AlbumKey = "later" };

        Assert.Collection(Cut(run),
            group => Assert.Equal(0, Assert.Single(group)),
            group => Assert.Collection(group, item => Assert.Equal(1, item), item => Assert.Equal(2, item)),
            group => Assert.Equal(3, Assert.Single(group)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    [InlineData(25)]
    [InlineData(40)]
    [InlineData(49)]
    public void ADifferentUnsureAlbumSeparatesRegardlessOfTheNextVehiclesDistance(int unsureAt)
    {
        var run = Run(Seen(0, "AB12CDE", 0.95), Seen(unsureAt, "LX671WW", 0.72), Seen(50, "EF34GHI", 0.95));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };
        run[2] = run[2] with { AlbumKey = "later" };

        Assert.Collection(Cut(run),
            group => Assert.Equal(0, Assert.Single(group)),
            group => Assert.Equal(1, Assert.Single(group)),
            group => Assert.Equal(2, Assert.Single(group)));
    }

    [Fact]
    public void AnAcceptedDifferentVehicleEndsTheReturnToTheEarlierSet()
    {
        var run = Run(Seen(0, "AB12CDE"), Seen(1, "ZZ55ZZZ", 0.72), Seen(10, "EF34GHI"), Seen(20, "AB12CDE"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        var sets = Cut(run);
        Assert.Equal(4, sets.Length);
        for (var index = 0; index < sets.Length; index++)
            Assert.Equal(index, Assert.Single(sets[index]));
    }

    [Fact]
    public void ASeparatedUnsureAlbumDoesNotJoinTwoDistinctAcceptedVehicles()
    {
        var run = Run(Seen(0, "PK20YHR"), Seen(1, "ZZ55ZZZ", 0.72), Seen(10, "PK201YHR"));
        run[0] = run[0] with { AlbumKey = "first" };
        run[1] = run[1] with { AlbumKey = "unsure" };

        var sets = Cut(run);
        Assert.Equal(3, sets.Length);
        for (var index = 0; index < sets.Length; index++)
            Assert.Equal(index, Assert.Single(sets[index]));
    }

    [Fact]
    public void EqualTimestampsUseRowIdAsAStableTieBreak()
    {
        var chat = Guid.NewGuid();
        var images = new[]
        {
            new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", "album", At) { RowId = 12 },
            new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", "album", At) { RowId = 10 },
            new WhatsAppGroupingPicture(Guid.NewGuid(), chat, "sender", "album", At) { RowId = 11 },
        };
        var ordered = WhatsAppVehicleGrouping.Order(images, item => item.TimestampUtc, item => item.RowId, item => item.MessageId).ToArray();
        Assert.Collection(ordered,
            item => Assert.Equal(10L, item.RowId),
            item => Assert.Equal(11L, item.RowId),
            item => Assert.Equal(12L, item.RowId));
        Assert.Equal(ordered.Select(item => item.MessageId), Assert.Single(WhatsAppBurstIntake.SendGroups(images)).Select(item => item.MessageId));
    }

    private static int[][] Cut(WhatsAppPlatedPicture[] run, IReadOnlyList<string>? linked = null)
    {
        var order = run.Select((picture, index) => (picture.MessageId, index)).ToDictionary(item => item.MessageId, item => item.index);
        return [.. WhatsAppVehicleGrouping.SplitByPlates(run, linked)
            .Select(set => set.Select(id => order[id]).ToArray())];
    }

    private static WhatsAppPlatedPicture[] Run(params (DateTimeOffset At, WhatsAppStoredPlateRead Read)[] pictures) =>
        [.. pictures.Select((picture, index) => new WhatsAppPlatedPicture(
            new Guid($"00000000-0000-0000-0000-0000000003{index:00}"), picture.At, picture.Read))];

    private static (DateTimeOffset At, WhatsAppStoredPlateRead Read) Seen(int seconds, string plate, double confidence = 0.95) =>
        (At.AddSeconds(seconds), Read(plate, confidence, VrmRecognitionOutcomeKind.Suggested));

    private static (DateTimeOffset At, WhatsAppStoredPlateRead Read) None(int seconds) =>
        (At.AddSeconds(seconds), Read(null, null, VrmRecognitionOutcomeKind.NoReadableResult));

    private static WhatsAppStoredPlateRead Read(string? plate, double? confidence, VrmRecognitionOutcomeKind outcome) =>
        new("whatsapp-staging/key", "AB", outcome, plate, confidence, "engine", "1", "hash", null, null);
}
