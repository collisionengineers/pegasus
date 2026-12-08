using System.Text.Json;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Web.Presentation;

/// <summary>
/// A message's receipts as the receipts dialog reads them, on the WhatsApp
/// page and on a Case's WhatsApp tab.
/// </summary>
internal static class WhatsAppReceiptsJson
{
    public static string Serialize(IReadOnlyList<WhatsAppReceiptRow> receipts) =>
        JsonSerializer.Serialize(receipts.Select(r => new
        {
            name = string.IsNullOrWhiteSpace(r.ReceiverName) ? OperatorLabels.WhatsApp.Recipient : r.ReceiverName,
            delivered = r.DeliveredAtUtc is { } d ? OperatorLabels.OfficeTime(d) : "—",
            read = r.ReadAtUtc is { } rd ? OperatorLabels.OfficeTime(rd) : "—",
            played = r.PlayedAtUtc is { } p ? OperatorLabels.OfficeTime(p) : "—"
        }));
}
