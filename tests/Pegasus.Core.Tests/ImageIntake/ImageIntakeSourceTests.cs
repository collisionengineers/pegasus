using Pegasus.Core.Cases;
using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.Tests.ImageIntake;

/// <summary>
/// What the chat behind a record's photographs suggests: a Principal's own
/// chat records its one active Principal, any other chat only advises.
/// </summary>
public sealed class ImageIntakeSourceTests
{
    private static readonly ImageIntakePrincipal Qdos = new(Guid.NewGuid(), "QDOS");
    private static readonly ImageIntakePrincipal Rjs = new(Guid.NewGuid(), "RJS");

    [Fact]
    public void APrincipalContactWithExactlyOneActivePrincipalIsRecordedAndSuggested()
    {
        var source = new ImageIntakeSource("A garage", ["Sam"], [Contact(ContactRole.Principal, Qdos)]);

        Assert.Equal(Qdos, source.PrincipalToRecord);
        Assert.Equal([Qdos], source.SuggestedPrincipals.ToArray());
    }

    [Fact]
    public void APrincipalContactWithNoneOrSeveralActivePrincipalsIsListedNotRecorded()
    {
        var several = new ImageIntakeSource("A garage", [], [Contact(ContactRole.Principal, Qdos, Rjs)]);
        Assert.Null(several.PrincipalToRecord);
        Assert.Equal(["QDOS", "RJS"], several.SuggestedPrincipals.Select(principal => principal.Code).ToArray());

        var none = new ImageIntakeSource("A garage", [], [Contact(ContactRole.Principal)]);
        Assert.Null(none.PrincipalToRecord);
        Assert.Empty(none.SuggestedPrincipals);
    }

    [Fact]
    public void AClaimSourceOrRepairerChatAdvisesItsPrincipalsAndRecordsNothing()
    {
        var source = new ImageIntakeSource(
            "A garage",
            [],
            [Contact(ContactRole.ClaimSource, Rjs), Contact(ContactRole.Repairer, Qdos)]);

        Assert.Null(source.PrincipalToRecord);
        Assert.Equal(["QDOS", "RJS"], source.SuggestedPrincipals.Select(principal => principal.Code).ToArray());
    }

    [Fact]
    public void ASuggestedPrincipalAppearsOnceInCodeOrderHoweverManyContactsNameIt()
    {
        var source = new ImageIntakeSource(
            "A garage",
            [],
            [Contact(ContactRole.Repairer, Rjs, Qdos), Contact(ContactRole.ClaimSource, Qdos)]);

        Assert.Equal(["QDOS", "RJS"], source.SuggestedPrincipals.Select(principal => principal.Code).ToArray());
    }

    [Fact]
    public void AChatWithNoConfirmedContactAdvisesNothing()
    {
        var source = new ImageIntakeSource("Oakwood group", ["Anonymous"], []);

        Assert.Empty(source.Contacts);
        Assert.Null(source.PrincipalToRecord);
        Assert.Empty(source.SuggestedPrincipals);
        Assert.Empty(source.ChatRegistrations);
        Assert.Null(source.SingleChatRegistration);
    }

    [Fact]
    public void PhotographsSentCloseTogetherTakeOneJoinedStretchOfTheChat()
    {
        var at = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);

        var intervals = ImageIntakeSource.CorrespondenceIntervals([at.AddMinutes(20), at, at.AddMinutes(10)]);

        var only = Assert.Single(intervals);
        Assert.Equal(at.AddMinutes(-15), only.From);
        Assert.Equal(at.AddMinutes(35), only.Through);
    }

    [Fact]
    public void PhotographsSentFarApartLeaveTheGapBetweenThemOut()
    {
        var at = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);

        var intervals = ImageIntakeSource.CorrespondenceIntervals([at.AddHours(2), at]);

        Assert.Collection(
            intervals,
            first =>
            {
                Assert.Equal(at.AddMinutes(-15), first.From);
                Assert.Equal(at.AddMinutes(15), first.Through);
            },
            second =>
            {
                Assert.Equal(at.AddHours(2).AddMinutes(-15), second.From);
                Assert.Equal(at.AddHours(2).AddMinutes(15), second.Through);
            });
    }

    [Fact]
    public void PhotographsExactlyThirtyMinutesApartJoinAndOneSecondMoreDoNot()
    {
        var at = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);

        Assert.Single(ImageIntakeSource.CorrespondenceIntervals([at, at.AddMinutes(30)]));
        Assert.Equal(2, ImageIntakeSource.CorrespondenceIntervals([at, at.AddMinutes(30).AddSeconds(1)]).Count);
    }

    [Fact]
    public void NoPhotographTakesNoChat() =>
        Assert.Empty(ImageIntakeSource.CorrespondenceIntervals([]));

    [Fact]
    public void ChatRegistrationsKeepDistinctOrderAndSingleChatRegistrationRequiresExactlyOne()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), ImageIntakeSource.CorrespondenceWindow);
        var at = new DateTimeOffset(2031, 5, 6, 10, 0, 0, TimeSpan.Zero);
        var single = new ImageIntakeSource("Oakwood group", ["Pat"], [])
        {
            RegistrationMessages =
            [
                new(Guid.NewGuid(), at, "Pat", "Photos for AB12 CDE", ["AB12CDE"]),
                new(Guid.NewGuid(), at.AddMinutes(1), "Pat", "Again ab12cde", ["ab12cde"])
            ]
        };
        Assert.Equal(["AB12CDE"], single.ChatRegistrations.ToArray());
        Assert.Equal("AB12CDE", single.SingleChatRegistration);

        var multiple = new ImageIntakeSource("Oakwood group", ["Pat"], [])
        {
            RegistrationMessages =
            [
                new(Guid.NewGuid(), at, "Pat", "AB12 CDE and XY34 ZZZ", ["AB12CDE", "XY34ZZZ"])
            ]
        };
        Assert.Equal(["AB12CDE", "XY34ZZZ"], multiple.ChatRegistrations.ToArray());
        Assert.Null(multiple.SingleChatRegistration);
    }

    private static ImageIntakeSourceContact Contact(ContactRole role, params ImageIntakePrincipal[] principals) =>
        new(Guid.NewGuid(), "A contact", role, principals);
}
