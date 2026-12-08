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

    private static readonly string[] NonContentTypes =
    [
        "album",
        "call_log",
        "ciphertext",
        "e2e_notification",
        "gp2",
        "groups_v4_invite",
        "interactive",
        "message_history_notice",
        "notification",
        "notification_template",
        "pinned_message",
        "protocol",
        "revoked",
        "system",
        "unknown"
    ];

    /// <summary>
    /// The types the lead ruled out of the classifier's windows on
    /// 8 December 2026, as the reader names them.
    /// </summary>
    public static readonly FrozenSet<string> NonContent = NonContentTypes.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsNonContent(string? messageType) =>
        messageType is not null && NonContent.Contains(messageType);
}
