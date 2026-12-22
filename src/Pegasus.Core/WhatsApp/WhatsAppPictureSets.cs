namespace Pegasus.Core.WhatsApp;

/// <summary>What decides whether a message belongs to the same set of pictures as the one before it in its chat.</summary>
public sealed record WhatsAppPictureSetPart(
    bool IsPicture,
    string SenderKey,
    DateTimeOffset TimestampUtc,
    bool CarriesWords,
    string Decision,
    IReadOnlyCollection<Guid> CaseIds);

/// <summary>
/// Which consecutive pictures of a chat show as one set, on the WhatsApp page's
/// thread and on its landing page alike: one sender's, no more than
/// <see cref="WhatsAppBurstIntake.Gap"/> apart, on one office day, with the
/// same standing Cases and decision. A later picture with words of its own, or
/// a reply, starts a set, so none of them is hidden.
/// </summary>
public static class WhatsAppPictureSets
{
    public const int MaximumPictures = 20;

    /// <summary>
    /// Whether <paramref name="next"/>, the message sent straight after
    /// <paramref name="last"/> in the chat, joins the set that
    /// <paramref name="first"/> starts and that holds <paramref name="count"/> pictures.
    /// </summary>
    public static bool Continues(
        WhatsAppPictureSetPart first,
        WhatsAppPictureSetPart last,
        WhatsAppPictureSetPart next,
        int count)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(last);
        ArgumentNullException.ThrowIfNull(next);
        return count < MaximumPictures
            && first.IsPicture
            && next.IsPicture
            && !next.CarriesWords
            && string.Equals(first.Decision, next.Decision, StringComparison.Ordinal)
            && string.Equals(first.SenderKey, next.SenderKey, StringComparison.Ordinal)
            && LondonCalendar.DateAt(first.TimestampUtc) == LondonCalendar.DateAt(next.TimestampUtc)
            && next.TimestampUtc - last.TimestampUtc <= WhatsAppBurstIntake.Gap
            && first.CaseIds.ToHashSet().SetEquals(next.CaseIds);
    }

    public static WhatsAppPictureSetPart PartOf(WhatsAppMessageRow message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return new(
            !message.Revoked
                && (message.HasFile || message.HasThumbnail)
                && WhatsAppContentTypes.IsPicture(message.MessageType, message.MimeType),
            SenderKey(
                message.FromMe, message.IsCollisionEngineersSender, message.SenderName, message.SenderPhone, message.ChatName),
            message.TimestampUtc,
            !string.IsNullOrWhiteSpace(message.Body)
                || !string.IsNullOrWhiteSpace(message.Caption)
                || !string.IsNullOrWhiteSpace(message.QuotedBody)
                || !string.IsNullOrWhiteSpace(message.QuotedStanzaId),
            message.Decision,
            [.. message.Cases.Select(chip => chip.CaseId)]);
    }

    /// <summary>
    /// Tells one sender of a chat from another: by phone number, else by name,
    /// else as the chat itself. The reader names the office account's own
    /// messages "Me", which is no name: it reads as Collision Engineers.
    /// </summary>
    public static string SenderKey(
        bool fromMe,
        bool isCollisionEngineersSender,
        string? senderName,
        string? senderPhone,
        string chatName)
    {
        if (fromMe)
        {
            return "me";
        }

        var side = isCollisionEngineersSender ? "ce" : "in";
        if (!string.IsNullOrWhiteSpace(senderPhone))
        {
            return $"{side}:phone:{senderPhone.Trim()}";
        }

        var named = !string.IsNullOrWhiteSpace(senderName)
            && !(isCollisionEngineersSender && string.Equals(senderName.Trim(), "Me", StringComparison.OrdinalIgnoreCase));
        var name = named ? senderName : isCollisionEngineersSender ? "Collision Engineers" : chatName;
        return $"{side}:name:{name}";
    }
}
