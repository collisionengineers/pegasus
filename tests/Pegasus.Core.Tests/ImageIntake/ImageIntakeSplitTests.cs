using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class ImageIntakeSplitTests
{
    private static readonly Guid Origin = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Email = Guid.NewGuid();

    /// <summary>
    /// The file a record was registered from stays, when it is itself the
    /// picture; an e-mail's own pictures may all be ticked; a picture inside a
    /// document never.
    /// </summary>
    [Fact]
    public void APictureThatIsAFileOfItsOwnCanLeaveARecordUnlessTheRecordStandsOnIt()
    {
        var (origin, second, attached, embedded) = (
            Image(Origin, ImageArrival.ReceivedFile), Image(Second, ImageArrival.ReceivedFile),
            Image(Email, ImageArrival.InEmail), Image(Email, ImageArrival.InDocument));
        ImageIntakeImage[] images = [origin, second, attached, embedded];

        Assert.Equal(Ids(second, attached), Ids(images, Detail()));
        Assert.Empty(ImageIntakeSplitRules.SplittableImages(Detail(), [second]));
        Assert.Empty(ImageIntakeSplitRules.SplittableImages(Detail() with { AssociatedCaseId = Guid.NewGuid() }, images));
        Assert.Empty(ImageIntakeSplitRules.SplittableImages(Detail() with { Custody = ImageCustodyState.Pending }, images));
        Assert.Empty(ImageIntakeSplitRules.SplittableImages(
            Detail(record => record with { State = ImageInitiatedCaseState.StaffClosed }), images));

        // A record made from one e-mail stands on no picture.
        ImageIntakeImage[] mailed = [Image(Origin, ImageArrival.InEmail), Image(Origin, ImageArrival.InEmail)];
        Assert.Equal(Ids(mailed), Ids(mailed, Detail(record => record with { SubmissionGroupId = null })));
    }

    /// <summary>Every copy of a picture counts: one that also came as a file of its own is that file.</summary>
    [Fact]
    public void APictureArrivedTheWayItsMostSeparateCopyDid()
    {
        var source = Asset(IntakeAssetKind.Source, 'a');
        var attached = Asset(IntakeAssetKind.Attachment, 'b');
        var inline = Asset(IntakeAssetKind.InlineImage, 'c');
        var embedded = Asset(IntakeAssetKind.EmbeddedImage, 'd');
        var alsoInAPdf = Asset(IntakeAssetKind.EmbeddedImage, 'B');
        IntakeAssetRecord[] assets = [source, attached, inline, embedded, alsoInAPdf];

        Assert.Equal(ImageArrival.ReceivedFile, ImageIntakeSplitRules.ArrivalOf(assets, source));
        Assert.Equal(ImageArrival.InEmail, ImageIntakeSplitRules.ArrivalOf(assets, attached));
        Assert.Equal(ImageArrival.InEmail, ImageIntakeSplitRules.ArrivalOf(assets, inline));
        Assert.Equal(ImageArrival.InDocument, ImageIntakeSplitRules.ArrivalOf(assets, embedded));
        Assert.Equal(ImageArrival.InEmail, ImageIntakeSplitRules.ArrivalOf(assets, alsoInAPdf));
        Assert.Equal([attached, alsoInAPdf], ImageIntakeSplitRules.CopiesOf(assets, attached.ContentHash));
    }

    [Fact]
    public void ASplitNeedsPicturesARegistrationAndAReasonThatFitsItsHistoryLine()
    {
        var request = new SplitImageIntakeRequest(
            IntakeRecord.VehicleImages(Guid.NewGuid()), [Second], "XY34ZZZ",
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "split", new string('r', ImageIntakeSplitRules.MaximumReasonLength));
        ImageIntakeSplitRules.Validate(request);

        Assert.Equal(ImageIntakeSplitRules.NothingSelected,
            Assert.Throws<ArgumentException>(() => ImageIntakeSplitRules.Validate(request with { AssetIds = [] })).Message);
        Assert.ThrowsAny<ArgumentException>(() => ImageIntakeSplitRules.Validate(request with { NormalizedVehicleRegistration = "" }));
        Assert.ThrowsAny<ArgumentException>(() => ImageIntakeSplitRules.Validate(request with { Reason = " " }));
        Assert.ThrowsAny<ArgumentException>(() => ImageIntakeSplitRules.Validate(request with { Reason = request.Reason + "r" }));
    }

    private static ImageIntakeDetail Detail(Func<ImageIntakeRecord, ImageIntakeRecord>? change = null)
    {
        var record = new ImageIntakeRecord(
            Guid.NewGuid(),
            new(Origin, new(IntakeSourceChannel.WhatsApp, "wa-first"), new string('a', 64), Guid.NewGuid()),
            "AB12CDE",
            "AB12CDE-01") with
        { SubmissionGroupId = Guid.NewGuid() };
        return new(change?.Invoke(record) ?? record, DateTimeOffset.UnixEpoch, null, null, ImageCustodyState.Confirmed);
    }

    private static IEnumerable<Guid> Ids(params ImageIntakeImage[] images) =>
        images.Select(image => image.AssetId!.Value).Order();

    private static IEnumerable<Guid> Ids(ImageIntakeImage[] images, ImageIntakeDetail detail) =>
        ImageIntakeSplitRules.SplittableImages(detail, images).Order();

    private static ImageIntakeImage Image(Guid receiptId, ImageArrival arrival) =>
        new(receiptId, "photo.jpg", "image/jpeg", IncomingArtifactCustodyState.Confirmed)
        {
            AssetId = Guid.NewGuid(),
            Arrival = arrival
        };

    private static IntakeAssetRecord Asset(IntakeAssetKind kind, char hash) => new(
        Guid.NewGuid(), "photos.eml", "photo.jpg", "image/jpeg", kind, IntakeAssetDisposition.Attachment,
        1, new string(hash, 64), "storage-key", null, null, null, null);
}
