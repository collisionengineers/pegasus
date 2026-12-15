using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Cases;

public sealed class ClaimantVatPolicyTests
{
    [Theory]
    [InlineData("Yes", true)]
    [InlineData("VAT Registered", true)]
    [InlineData("is VAT registered", true)]
    [InlineData("VAT registered", true)]
    [InlineData("isn't VAT registered", false)]
    [InlineData("No", false)]
    [InlineData("Not VAT Registered", false)]
    [InlineData("Not VAT registered", false)]
    public void InstructionPhrasesAreReadAsTheirDecisions(string input, bool expected)
    {
        Assert.True(ClaimantVatPolicy.TryParseInstruction(input, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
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
