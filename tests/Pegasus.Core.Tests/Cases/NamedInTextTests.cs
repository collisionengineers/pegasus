using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Cases;

/// <summary>
/// Which parts of an instruction's text can name a contact: its words, not the
/// addresses where a business is reached. Synthetic names and addresses only.
/// </summary>
public sealed class NamedInTextTests
{
    [Theory]
    [InlineData("email", "Reply to desk@ensurance-claims.co.uk today", "Reply to   today")]
    [InlineData("email-in-brackets", "(desk@ensurance-claims.co.uk)", "( )")]
    [InlineData("email-after-colon", "Email:desk@ensurance-claims.co.uk.", "Email: .")]
    [InlineData("scheme", "See https://www.ensurance-claims.co.uk/a/b?c=1 now", "See   now")]
    [InlineData("www", "See www.ensurance-claims.co.uk, then", "See  , then")]
    [InlineData("bare-co-uk", "From ensurance-claims.co.uk.", "From  .")]
    [InlineData("bare-com", "Visit quaysidemotors.com", "Visit  ")]
    [InlineData("capitals", "DESK@ENSURANCE-CLAIMS.CO.UK", " ")]
    public void AnAddressIsTakenOutOfTheText(string row, string text, string expected)
    {
        Assert.NotEmpty(row);

        Assert.Equal(expected, NamedInText.WithoutAddresses(text));
    }

    [Theory]
    [InlineData("initials", "The introducer is called M.a Bodyshop Ltd. Please inspect.")]
    [InlineData("stop-in-name", "Introduced by St.Albans Garage")]
    [InlineData("sentence-end", "Collected from Quayside Motors.Please call back.")]
    [InlineData("ampersand", "Smith & Sons Ltd.")]
    [InlineData("plain", "Introduced by Connexus")]
    [InlineData("suffix-inside-word", "Contact the community.informal team")]
    public void WordsThatAreNotAnAddressAreLeftAlone(string row, string text)
    {
        Assert.NotEmpty(row);

        Assert.Equal(text, NamedInText.WithoutAddresses(text));
    }
}
