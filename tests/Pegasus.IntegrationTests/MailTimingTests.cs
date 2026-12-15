using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Pegasus.Web.Pages;

namespace Pegasus.IntegrationTests;

public sealed class MailTimingTests
{
    [Theory]
    [InlineData("now", "2026-12-16T16:00")]
    [InlineData("invalid", "")]
    public void ContradictoryOrUnknownTimingIsRefused(string choice, string time)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/x-www-form-urlencoded";
        request.Form = new FormCollection(new Dictionary<string, StringValues>
        {
            ["sendTiming"] = choice,
            ["sendAt"] = time
        });
        Assert.Equal("Choose a future time.",
            Assert.Throws<ArgumentException>(() => MailTiming.Requested(request, out _)).Message);
    }
}
