using System.Collections.Frozen;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Which WhatsApp message types carry nothing a Case can be about: album
/// containers, call logs, protocol and system notices, and the reader's
/// fallback for a type it does not know. Those Pegasus holds are shown like
/// any message, but a caller acting after the automatic association is offered
/// none of them, and a link or mark acting only on what it read takes none.
/// An album's container and a photograph's HD copy are not kept at all
/// (<see cref="IsKept"/>).
/// </summary>
public static class WhatsAppContentTypes
{
    /// <summary>The reader's type for a photograph.</summary>
    public const string Image = "image";

    /// <summary>The reader's type for the message that stands for an album; its pictures are messages of their own.</summary>
    public const string Album = "album";

    /// <summary>
    /// Whether Pegasus keeps a message, from its type and the type of the
    /// message it names as its parent (null when it names none or Pegasus
    /// does not hold it). An album's container holds nothing but its
    /// pictures' place. WhatsApp sends an HD photograph twice, the standard
    /// copy and then an HD copy whose parent is the standard copy's own
    /// message, where an album picture's parent is the container; only the
    /// standard copy is kept (operator, 29 December 2026).
    /// </summary>
    public static bool IsKept(string? messageType, string? parentMessageType) =>
        !string.Equals(messageType, Album, StringComparison.OrdinalIgnoreCase)
        && !(string.Equals(messageType, Image, StringComparison.OrdinalIgnoreCase)
            && string.Equals(parentMessageType, Image, StringComparison.OrdinalIgnoreCase));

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
