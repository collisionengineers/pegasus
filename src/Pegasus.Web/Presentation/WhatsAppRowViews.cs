using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Presentation;

/// <summary>
/// The chat view a row of a WhatsApp list opens in.
/// <see cref="FromOverview"/>: the row stands on the landing page, and its
/// Confirm and Dismiss return there.
/// </summary>
public sealed record WhatsAppRowRoute(
    WhatsAppChatScope Scope,
    WhatsAppContactFilter? Contact = null,
    string? Category = null,
    string? Search = null,
    int ChatSkip = 0,
    bool FromOverview = false);

/// <summary>One suggested chat-to-contact link, on the Suggested links view and the landing page.</summary>
public sealed record WhatsAppSuggestedRowView(WhatsAppSuggestedLinkRow Link, WhatsAppRowRoute Route, bool IsSelected = false);

/// <summary>One chat, on the chat list and the landing page.</summary>
public sealed record WhatsAppChatRowView(WhatsAppChatRow Chat, WhatsAppRowRoute Route, DateTimeOffset NowUtc, bool IsSelected = false);

/// <summary>One set of received pictures on the landing page.</summary>
public sealed record WhatsAppPictureTileView(WhatsAppReceivedPictures Set, DateTimeOffset NowUtc);
