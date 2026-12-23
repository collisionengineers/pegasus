using System.Globalization;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;

namespace Pegasus.Web.Presentation;

/// <summary>
/// One file of a conversation message: its Type word, its glyph, and what
/// its row offers (v54 D10). A file with a retained asset
/// has its download; an image or a PDF is also viewed inline, and a Word
/// file Box holds as its PDF rendering. A file with no asset is a plain row.
/// </summary>
/// <param name="DownloadHref">The retained file itself; null where the message's files were not retained as assets.</param>
/// <param name="ViewHref">The inline address the viewer draws; null where it draws nothing of the file's own.</param>
/// <param name="ViewMediaType">What the viewer draws <paramref name="ViewHref"/> as.</param>
/// <param name="PdfHref">The PDF rendering of a Word file Box holds.</param>
public sealed record MailConversationFile(
    RetainedMailAttachment Attachment,
    string? TypeLabel,
    string Glyph,
    string? DownloadHref = null,
    string? ViewHref = null,
    string? ViewMediaType = null,
    string? PdfHref = null);

/// <summary>
/// One message of the dialog's stack (v54 D1 to D4): who sent it, its
/// direction, its recipients line, its time, its text and its files.
/// </summary>
/// <param name="Key">The message's id, or <c>quoted-N</c> for a quoted message Pegasus does not keep.</param>
/// <param name="DirectionCode">received, sent or quoted.</param>
/// <param name="TimeAttribute">The <c>datetime</c> value of its time; null where the time is the header's own text or absent.</param>
/// <param name="Body">The presented text; null when it has none.</param>
/// <param name="AsSentId">The kept message whose view as sent the row offers (v54 D5, D6); null when it offers none.</param>
/// <param name="AsSentVersion">The kept original's version, which names the view's address; null when not known.</param>
public sealed record MailConversationRow(
    string Key,
    string DirectionCode,
    string DirectionLabel,
    string Who,
    string? Address,
    IReadOnlyList<string> RouteParts,
    string? TimeAttribute,
    string? TimeText,
    string Excerpt,
    MailBodyPresentation.Presented? Body,
    IReadOnlyList<MailConversationFile> Files,
    bool IsOpened,
    Guid? AsSentId = null,
    string? AsSentVersion = null);

/// <summary>
/// An e-mail conversation as the rows <c>Pages/Shared/_MailConversation.cshtml</c>
/// draws: the message dialog and page, and beside the form while staff answer
/// a message.
/// </summary>
public static class MailConversation
{
    /// <summary>The longest a folded message's one line of text runs before it is cut.</summary>
    private const int ExcerptLength = 120;

    private const string SenderNotRecorded = "Sender not recorded";

    /// <summary>
    /// The conversation of <paramref name="detail"/>, oldest first. A message
    /// read without its conversation is one row of its own.
    /// </summary>
    /// <param name="asSentVersion">The rules a view as sent is rendered by, which name its address.</param>
    public static IReadOnlyList<MailConversationRow> Rows(RetainedMailDetail detail, string? asSentVersion)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var summary = detail.Summary;
        var openedId = summary.Id;
        // The opened message names its sender as the record always has: the
        // proven original sender of a staff forward, whose forwarder is on
        // its recipients line.
        var openedName = Pages.Mail.IndexModel.ForwarderLine(summary) is null ? summary.SenderDisplayName : null;
        var openedAddress = summary.EffectiveSenderAddress ?? summary.SenderAddress;
        if (detail.Conversation is not { Count: > 0 } conversation)
        {
            return
            [
                Row(
                    openedId.ToString("D"),
                    detail.Folder == MailFolderScope.Sent ? RetainedMailDirection.Sent : RetainedMailDirection.Received,
                    openedName,
                    openedAddress,
                    RouteParts(detail),
                    summary.ReceivedAtUtc,
                    quotedSentLocal: null,
                    quotedSentText: null,
                    detail.BodyPlainText,
                    detail.Attachments,
                    summary.IntakeReceiptId,
                    isOpened: true)
            ];
        }

        var rows = new List<MailConversationRow>(conversation.Count);
        var quoted = 0;
        foreach (var message in conversation)
        {
            var isOpened = message.Id == openedId;
            rows.Add(Row(
                message.Id is { } id ? id.ToString("D") : $"quoted-{++quoted}",
                message.Direction,
                // A staff forward's row names its original sender where the forwarded
                // header gave a name: the record itself knows only the address.
                isOpened ? openedName ?? message.SenderDisplayName : message.SenderDisplayName,
                isOpened ? openedAddress : message.SenderAddress,
                // The opened message's line is the record's own, as it always read.
                isOpened
                    ? RouteParts(detail)
                    : RouteParts(message.ForwardedByAddress, message.ToAddresses, message.CcAddresses),
                message.ReceivedAtUtc,
                message.QuotedSentLocal,
                message.QuotedSentText,
                message.Text,
                // A quoted message has no files of its own.
                message.Direction == RetainedMailDirection.Quoted ? [] : message.Attachments,
                message.IntakeReceiptId,
                isOpened) with
            {
                // Only a kept message offers its view as sent (v54 D5, D6).
                AsSentId = message.OffersAsSent ? message.Id : null,
                // The address names the original and the rules it was rendered by, so a
                // browser's kept copy is never one made under older rules.
                AsSentVersion = message.OffersAsSent && !string.IsNullOrWhiteSpace(message.AsSentVersion)
                    && asSentVersion is not null
                    ? GetMailAsSent.VersionOf(message.AsSentVersion, asSentVersion)
                    : null
            });
        }
        return rows;
    }

    private static MailConversationRow Row(
        string key,
        RetainedMailDirection direction,
        string? senderDisplayName,
        string? senderAddress,
        IReadOnlyList<string> routeParts,
        DateTimeOffset? receivedAtUtc,
        DateTime? quotedSentLocal,
        string? quotedSentText,
        string? text,
        IReadOnlyList<RetainedMailAttachment> attachments,
        Guid? intakeReceiptId,
        bool isOpened)
    {
        var name = string.IsNullOrWhiteSpace(senderDisplayName) ? null : senderDisplayName.Trim();
        var address = string.IsNullOrWhiteSpace(senderAddress) ? null : senderAddress.Trim();
        var (timeAttribute, timeText) = (receivedAtUtc, quotedSentLocal) switch
        {
            ({ } received, _) => (received.ToString("O", CultureInfo.InvariantCulture), OperatorLabels.OfficeTime(received)),
            // A quoted header's time is the wall-clock time it wrote, in no zone.
            (null, { } local) => (
                local.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
                local.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)),
            _ => ((string?)null, string.IsNullOrWhiteSpace(quotedSentText) ? null : quotedSentText.Trim())
        };
        return new(
            key,
            direction switch
            {
                RetainedMailDirection.Sent => "sent",
                RetainedMailDirection.Quoted => "quoted",
                _ => "received"
            },
            OperatorLabels.Inbox.Direction(direction),
            name ?? address ?? SenderNotRecorded,
            address,
            routeParts,
            timeAttribute,
            timeText,
            Excerpt(text),
            string.IsNullOrWhiteSpace(text) ? null : MailBodyPresentation.Present(text),
            attachments.Select(attachment => FileOf(attachment, intakeReceiptId)).ToArray(),
            isOpened);
    }

    private static MailConversationFile FileOf(RetainedMailAttachment attachment, Guid? intakeReceiptId)
    {
        var kind = CaseDocumentPreviews.KindOf(attachment.MediaType, attachment.FileName);
        var typeLabel = OperatorLabels.Inbox.FileType(kind);
        var glyph = kind switch
        {
            CaseDocumentPreviewKind.Pdf => "icon-file-text",
            CaseDocumentPreviewKind.Image => "icon-file-image",
            _ => "icon-file"
        };
        if (intakeReceiptId is not { } receiptId || attachment.IntakeAssetId is not { } assetId)
        {
            return new(attachment, typeLabel, glyph);
        }
        // The viewer draws a PDF or an admitted image itself, before a Case
        // as after; a Word file only as the rendering Box makes of
        // its copy. Another image type is the download the route answers.
        var drawn = kind == CaseDocumentPreviewKind.Pdf
            || (kind == CaseDocumentPreviewKind.Image
                && CaseDocumentPreviews.IsInlineIntakeImage(attachment.MediaType));
        return new(
            attachment,
            typeLabel,
            glyph,
            DownloadHref: IntakeImageAddress.Asset(receiptId, assetId, contentHash: null),
            ViewHref: drawn ? IntakeImageAddress.AssetView(receiptId, assetId) : null,
            ViewMediaType: drawn
                ? CaseDocumentPreviews.ShownMediaType(attachment.MediaType, attachment.FileName)
                : null,
            PdfHref: kind == CaseDocumentPreviewKind.WordAsPdf && attachment.IsHeldInBox
                ? IntakeImageAddress.AssetPdf(receiptId, assetId)
                : null);
    }

    /// <summary>A folded message's one line: its text with the whitespace collapsed, cut near <see cref="ExcerptLength"/>.</summary>
    private static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= ExcerptLength
            ? collapsed
            : string.Concat(collapsed.AsSpan(0, ExcerptLength).TrimEnd(), "…");
    }

    /// <summary>A message's recipients line: its forwarder and its To and Cc recipients.</summary>
    private static List<string> RouteParts(RetainedMailDetail detail) =>
        RouteParts(Pages.Mail.IndexModel.ForwarderLine(detail.Summary), detail.ToAddresses, detail.CcAddresses);

    private static List<string> RouteParts(
        string? forwarder,
        IReadOnlyList<string> toAddresses,
        IReadOnlyList<string> ccAddresses)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(forwarder))
        {
            parts.Add($"Forwarded by {forwarder}");
        }
        if (toAddresses.Count > 0)
        {
            parts.Add($"To {string.Join(", ", toAddresses)}");
        }
        if (ccAddresses.Count > 0)
        {
            parts.Add($"Cc {string.Join(", ", ccAddresses)}");
        }
        return parts;
    }
}
