using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Cases;

public sealed class ClaimantVatPolicyTests
{
    [Theory]
    [InlineData("yes", "Yes", true)]
    [InlineData("vat-title", "VAT Registered", true)]
    [InlineData("is-vat", "is VAT registered", true)]
    [InlineData("vat-lower", "VAT registered", true)]
    [InlineData("isnt-vat", "isn't VAT registered", false)]
    [InlineData("no", "No", false)]
    [InlineData("not-title", "Not VAT Registered", false)]
    [InlineData("not-lower", "Not VAT registered", false)]
    public void InstructionPhrasesAreReadAsTheirDecisions(string key, string input, bool expected)
    {
        Assert.NotEmpty(key);
        Assert.True(ClaimantVatPolicy.TryParseInstruction(input, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("Address:")]
    [InlineData("true")]
    public void UnknownInstructionIsNotANegativeDecision(string input) =>
        Assert.False(ClaimantVatPolicy.TryParseInstruction(input, out _));

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void StoredFlagsAreParsedSeparately(string input, bool expected)
    {
        Assert.True(ClaimantVatPolicy.TryParseFlag(input, out var value));
        Assert.Equal(expected, value);
        Assert.False(ClaimantVatPolicy.TryParseFlag("Yes", out _));
    }
}
