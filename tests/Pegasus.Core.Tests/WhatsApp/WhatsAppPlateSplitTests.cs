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
