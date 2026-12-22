using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class ImageIntakeSplitTests
{
    private static readonly Guid Origin = Guid.NewGuid();
    private static readonly Guid Second = Guid.NewGuid();
    private static readonly Guid Email = Guid.NewGuid();

    [Fact]
    public void OnlyASinglePictureFileOtherThanTheOriginCanLeaveARecord()
    {
        ImageIntakeImage[] images =
        [
            Image(Origin, received: true), Image(Second, received: true),
            Image(Email, received: false), Image(Email, received: false)
        ];

        Assert.Equal(Second, Assert.Single(ImageIntakeSplitRules.SplittableReceipts(Detail(), images)));
        Assert.Empty(ImageIntakeSplitRules.SplittableReceipts(Detail() with { AssociatedCaseId = Guid.NewGuid() }, images));
        Assert.Empty(ImageIntakeSplitRules.SplittableReceipts(Detail() with { Custody = ImageCustodyState.Pending }, images));
        Assert.Empty(ImageIntakeSplitRules.SplittableReceipts(
            Detail(record => record with { State = ImageInitiatedCaseState.StaffClosed }), images));
        Assert.Empty(ImageIntakeSplitRules.SplittableReceipts(
            Detail(record => record with { SubmissionGroupId = null }), images));
    }

    [Fact]
    public void ASplitNeedsPicturesARegistrationAndAReasonThatFitsItsHistoryLine()
    {
        var request = new SplitImageIntakeRequest(
            IntakeRecord.VehicleImages(Guid.NewGuid()), [Second], "XY34ZZZ",
            ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]), "split", new string('r', ImageIntakeSplitRules.MaximumReasonLength));
        ImageIntakeSplitRules.Validate(request);

        Assert.Equal(ImageIntakeSplitRules.NothingSelected,
            Assert.Throws<ArgumentException>(() => ImageIntakeSplitRules.Validate(request with { ReceiptIds = [] })).Message);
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

    private static ImageIntakeImage Image(Guid receiptId, bool received) =>
        new(receiptId, "photo.jpg", "image/jpeg", IncomingArtifactCustodyState.Confirmed) { IsReceivedFile = received };
}
