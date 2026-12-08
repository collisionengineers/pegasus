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
    }

    private static ImageIntakeSourceContact Contact(ContactRole role, params ImageIntakePrincipal[] principals) =>
        new(Guid.NewGuid(), "A contact", role, principals);
}
