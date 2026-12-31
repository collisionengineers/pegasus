using Pegasus.Web.Presentation;

namespace Pegasus.IntegrationTests;

public sealed class RefusalTextTests
{
    [Fact]
    public void WithoutParameterTailRemovesOnlyTheArgumentExceptionTrailer()
    {
        Assert.Equal(
            "The vehicle registration can contain only letters, digits and spaces.",
            RefusalText.WithoutParameterTail(
                new ArgumentException(
                    "The vehicle registration can contain only letters, digits and spaces.",
                    "VehicleRegistration")));
        Assert.Equal(
            "The vehicle registration can contain only letters, digits and spaces.",
            RefusalText.WithoutParameterTail(
                new ArgumentException(
                    "The vehicle registration can contain only letters, digits and spaces.")));
        Assert.Equal(
            "The case changed while you were working.",
            RefusalText.WithoutParameterTail(
                new InvalidOperationException("The case changed while you were working.")));
        Assert.Equal(
            "The value (in brackets) is invalid.",
            RefusalText.WithoutParameterTail(
                new ArgumentException("The value (in brackets) is invalid.", "value")));
    }
}
