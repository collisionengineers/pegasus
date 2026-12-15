using System.Collections.Frozen;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Which WhatsApp message types carry nothing a Case can be about: album
/// containers, call logs, protocol and system notices, and the reader's
/// fallback for a type it does not know. They are synced and shown like any
/// message, but a caller acting after the automatic association is offered
/// none of them, and a link or mark acting only on what it read takes none.
/// </summary>
public static class WhatsAppContentTypes
{
    /// <summary>The reader's type for a photograph.</summary>
    public const string Image = "image";

    private static string[] LoadNonContentTypes()
    {
        using var stream = typeof(WhatsAppContentTypes).Assembly.GetManifestResourceStream(
            "Pegasus.Core.WhatsApp.non-content-types.json")
            ?? throw new InvalidOperationException("The WhatsApp content types resource is missing.");
        return System.Text.Json.JsonSerializer.Deserialize<string[]>(stream)
            ?? throw new InvalidOperationException("The WhatsApp content types resource is empty.");
    }

    /// <summary>
    /// The types the lead ruled out of the classifier's windows on
    /// 8 December 2026, as the reader names them.
    /// </summary>
    public static readonly FrozenSet<string> NonContent = LoadNonContentTypes().ToFrozenSet(StringComparer.Ordinal);

    public static bool IsNonContent(string? messageType) =>
        messageType is not null && NonContent.Contains(messageType);

    /// <summary>
    /// Whether a message is a picture: of the reader's image type, or carrying
    /// a file of an image media type (Image Intake files a JPEG or PNG by its
    /// media type, whatever the message type). A sticker is not a picture, and
    /// neither is a video, a voice note, another document or an album's
    /// container message.
    /// </summary>
    public static bool IsPicture(string? messageType, string? mimeType) =>
        !string.Equals(messageType, "sticker", StringComparison.OrdinalIgnoreCase)
        && (string.Equals(messageType, Image, StringComparison.OrdinalIgnoreCase)
            || (mimeType is not null && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)));
}
