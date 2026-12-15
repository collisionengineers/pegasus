using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.Tests.ImageIntake;

public sealed class ImageIntakeGroupRoutingPolicyTests
{
    [Fact]
    public void PlateOverviewAndUnreadableDamageCloseupShareOneCase()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
    }

    [Fact]
    public void ConflictingReadsRouteToUnidentifiedWithSpecificReason()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.Suggested, "BD05", 0.95)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void ATruncatedReadBesideTheFullReadIsOneRegistration()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24", 0.85),
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYD", 0.89)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AK24UYD", result.NormalizedRegistration);
    }

    [Fact]
    public void TwoFullPlatesStillConflict()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYD", 0.89),
            Member(VrmRecognitionOutcomeKind.Suggested, "AK24UYE", 0.89)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void ConflictingPhotographsWithinOnePdfRouteToUnidentified()
    {
        var receiptId = Guid.NewGuid();
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            new(receiptId, true, VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            new(receiptId, true, VrmRecognitionOutcomeKind.Suggested, "BD05", 0.95)
        ],
        expectedMemberCount: 1);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("conflicting_vrms", result.ReasonCode);
    }

    [Fact]
    public void AllUnreadableImagesRouteToUnidentifiedWithSpecificReason()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("group_no_accepted_vrm", result.ReasonCode);
    }

    [Fact]
    public void IncompleteMemberWaitsWithoutRouting()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
            [Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95)],
            expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.WaitingForMembers, result.Decision);
    }

    /// <summary>
    /// One usable registration hands the group to Image intake; no group
    /// associates a Case while it routes.
    /// </summary>
    [Fact]
    public void OneUsableVrmHandsOffToImageIntake()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
        Assert.Equal("group_single_vrm", result.ReasonCode);
    }

    /// <summary>
    /// Upload planning, 13 September: a member that could not be read travels
    /// with the group. It is flagged on its row, never decides for the group, and
    /// a group of nothing but unreadable files is one Unidentified item.
    /// </summary>
    [Fact]
    public void AMemberThatCouldNotBeReadTravelsWithTheGroupAndDoesNotVetoIt()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            Member(VrmRecognitionOutcomeKind.Suggested, "AC04", 0.95),
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.TechnicalFailure, null, null, "corrupt", CouldNotBeRead: true)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, result.Decision);
        Assert.Equal("AC04", result.NormalizedRegistration);
    }

    [Fact]
    public void AGroupOfOnlyUnreadableFilesIsOneUnidentifiedItem()
    {
        var result = ImageIntakeGroupRoutingPolicy.Evaluate(
        [
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.TechnicalFailure, null, null, "corrupt", CouldNotBeRead: true),
            new(Guid.NewGuid(), false, VrmRecognitionOutcomeKind.NoReadableResult, null, null, null, CouldNotBeRead: true)
        ],
        expectedMemberCount: 2);

        Assert.Equal(ImageIntakeGroupRoutingDecision.RouteToUnidentified, result.Decision);
        Assert.Equal("group_could_not_be_read", result.ReasonCode);
    }

    [Theory]
    [InlineData("AB12CDE", 0.705, "AB12CDE")]
    [InlineData("AB12CD", 0.705, "AB12CDE")]
    [InlineData("AB12CDF", 0.705, null)]
    [InlineData("AB121CDE", 0.705, "AB12CDE")]
    [InlineData("AB12CD", 0.80, "AB12CD")]
    public void OnlyAnUnsureReadTakesTheUniqueConfirmedRegistration(string read, double score, string? expected)
    {
        var routing = ImageIntakeGroupRoutingPolicy.Evaluate(
            [Member(VrmRecognitionOutcomeKind.Suggested, read, score)], 1, ["AB12CDE", "AB12CDE", "XY34ZZZ"]);
        Assert.Equal(expected, routing.NormalizedRegistration);
        Assert.Equal(expected is null ? ImageIntakeGroupRoutingDecision.RouteToUnidentified
            : ImageIntakeGroupRoutingDecision.HandOffToImageIntake, routing.Decision);
    }

    [Fact]
    public void ConfirmationRequiresOneDistinctMatchAndJoinsTheGroupsOtherReads()
    {
        var unsure = Member(VrmRecognitionOutcomeKind.Suggested, "AB12CD", 0.705);
        Assert.Equal("group_no_accepted_vrm", ImageIntakeGroupRoutingPolicy.Evaluate(
            [unsure], 1, ["AB12CDE", "AB12CDF"]).ReasonCode);
        Assert.Equal("conflicting_vrms", ImageIntakeGroupRoutingPolicy.Evaluate(
            [unsure, Member(VrmRecognitionOutcomeKind.Suggested, "XY34ZZZ", 0.90)], 2, ["AB12CDE"]).ReasonCode);
        Assert.Equal("group_no_accepted_vrm", ImageIntakeGroupRoutingPolicy.Evaluate(
            [unsure, Member(VrmRecognitionOutcomeKind.Suggested, "XY34ZZZ", 0.70)], 2).ReasonCode);
    }

    [Fact]
    public void AGroupWithNoReadablePlateTakesThePlateItsRunInheritedAndOnlyThen()
    {
        var closeups = new[]
        {
            Member(VrmRecognitionOutcomeKind.NoReadableResult, null, null),
            Member(VrmRecognitionOutcomeKind.Suggested, "AB12CD", 0.705)
        };

        var inherited = ImageIntakeGroupRoutingPolicy.Evaluate(closeups, 2, null, "AB12CDE");
        Assert.Equal(ImageIntakeGroupRoutingDecision.HandOffToImageIntake, inherited.Decision);
        Assert.Equal("AB12CDE", inherited.NormalizedRegistration);
        Assert.Equal("group_inherited_plate_vrm", inherited.ReasonCode);

        // Its own accepted read always decides, a failed read is still a failure.
        Assert.Equal("EF34GHI", ImageIntakeGroupRoutingPolicy.Evaluate(
            [Member(VrmRecognitionOutcomeKind.Suggested, "EF34GHI", 0.95)], 1, null, "AB12CDE").NormalizedRegistration);
        Assert.Equal(ImageIntakeGroupRoutingDecision.TechnicalFailure, ImageIntakeGroupRoutingPolicy.Evaluate(
            [Member(VrmRecognitionOutcomeKind.TechnicalFailure, null, null)], 1, null, "AB12CDE").Decision);
        Assert.Equal("group_no_accepted_vrm", ImageIntakeGroupRoutingPolicy.Evaluate(closeups, 2).ReasonCode);
    }

    private static ImageIntakeGroupMemberRecognition Member(
        VrmRecognitionOutcomeKind outcome,
        string? registration,
        double? confidence) =>
        new(Guid.NewGuid(), true, outcome, registration, confidence);
}
