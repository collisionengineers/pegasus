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

    [Theory]
    [InlineData("image", null, true)]
    [InlineData("image", "image/jpeg", true)]
    [InlineData("IMAGE", null, true)]
    [InlineData("document", "image/png", true)]
    [InlineData("document", "IMAGE/JPEG", true)]
    [InlineData("sticker", "image/webp", false)]
    [InlineData("sticker", null, false)]
    [InlineData("video", "video/mp4", false)]
    [InlineData("document", "application/pdf", false)]
    [InlineData("document", null, false)]
    [InlineData("text", null, false)]
    [InlineData("album", null, false)]
    [InlineData(null, null, false)]
    public void OnlyAnImageOrAnImageFileIsAPicture(string? messageType, string? mimeType, bool picture) =>
        Assert.Equal(picture, WhatsAppContentTypes.IsPicture(messageType, mimeType));

    [Theory]
    [InlineData("image", null, true)]
    [InlineData("image", "album", true)]
    [InlineData("image", "video", true)]
    [InlineData("image", "image", false)]
    [InlineData("IMAGE", "Image", false)]
    [InlineData("album", null, false)]
    [InlineData("album", "image", false)]
    [InlineData("chat", "image", true)]
    [InlineData("unknown", "image", true)]
    [InlineData("video", "video", true)]
    [InlineData(null, "image", true)]
    public void AnAlbumsOwnMessageAndAPicturesHdCopyAreNotKept(string? messageType, string? parentMessageType, bool kept) =>
        Assert.Equal(kept, WhatsAppContentTypes.IsKept(messageType, parentMessageType));
}
