using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.WhatsApp;

public sealed class WhatsAppContentTypesTests
{
    [Theory]
    [InlineData("album")]
    [InlineData("call_log")]
    [InlineData("ciphertext")]
    [InlineData("e2e_notification")]
    [InlineData("gp2")]
    [InlineData("groups_v4_invite")]
    [InlineData("interactive")]
    [InlineData("message_history_notice")]
    [InlineData("notification")]
    [InlineData("notification_template")]
    [InlineData("pinned_message")]
    [InlineData("protocol")]
    [InlineData("revoked")]
    [InlineData("system")]
    [InlineData("unknown")]
    public void NonContentTypesAreExact(string type)
    {
        Assert.True(WhatsAppContentTypes.IsNonContent(type));
        Assert.False(WhatsAppContentTypes.IsNonContent($" {type} "));
        Assert.False(WhatsAppContentTypes.IsNonContent(type.ToUpperInvariant()));
    }
}
