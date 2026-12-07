using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Cases;

/// <summary>
/// Which parts of an instruction's text can name a contact: its words, not the
/// addresses where a business is reached. The text is cut at each address, so
/// the pieces are shown joined with "|". Synthetic names and addresses only.
/// </summary>
public sealed class NamedInTextTests
{
    [Theory]
    [InlineData("email", "Reply to desk@ensurance-claims.co.uk today", "Reply to | today")]
    [InlineData("email-in-brackets", "(desk@ensurance-claims.co.uk)", "(|)")]
    [InlineData("email-after-colon", "Email:desk@ensurance-claims.co.uk.", "Email:|.")]
    [InlineData("two-emails", "a@b.com and c@d.com", "| and |")]
    [InlineData("scheme", "See https://www.ensurance-claims.co.uk/a/b?c=1 now", "See | now")]
    [InlineData("www", "See www.ensurance-claims.co.uk, then", "See |, then")]
    [InlineData("bare-co-uk", "From ensurance-claims.co.uk.", "From |.")]
    [InlineData("bare-ltd", "From ensurance-claims.ltd", "From |")]
    [InlineData("bare-co", "ensurance-claims.co", "|")]
    [InlineData("bare-lower-case", "Visit quaysidemotors.com", "Visit |")]
    [InlineData("bare-hyphen-capitals", "FROM ENSURANCE-CLAIMS.CO.UK", "FROM |")]
    [InlineData("email-capitals", "DESK@ENSURANCE-CLAIMS.CO.UK", "|")]
    [InlineData("scheme-capitals", "HTTPS://WWW.EXAMPLE.CO/A", "|")]
    public void TheTextIsCutAtEachAddress(string row, string text, string expected)
    {
        Assert.NotEmpty(row);

        Assert.Equal(expected, string.Join('|', NamedInText.SplitAtAddresses(text)));
    }

    [Theory]
    [InlineData("initials", "The introducer is called M.a Bodyshop Ltd. Please inspect.")]
    [InlineData("stop-in-name", "Introduced by St.Albans Garage")]
    [InlineData("capitalised-suffix-word", "Introduced by A.EU Garage")]
    [InlineData("capitalised-com", "X.COM Ltd")]
    [InlineData("sentence-end", "Collected from Quayside Motors.Please call back.")]
    [InlineData("lower-case-after-name", "Collected from Quayside Motors.please call back.")]
    [InlineData("ampersand", "Smith & Sons Ltd.")]
    [InlineData("plain", "Introduced by Connexus")]
    public void WordsThatAreNotAnAddressAreOnePiece(string row, string text)
    {
        Assert.NotEmpty(row);

        Assert.Equal(text, Assert.Single(NamedInText.SplitAtAddresses(text)));
    }
}
