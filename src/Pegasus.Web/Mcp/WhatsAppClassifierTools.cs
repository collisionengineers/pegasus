using System.Collections.Frozen;
using System.Security.Claims;
using OpenIddict.Abstractions;

namespace Pegasus.Web.Mcp;

internal static class WhatsAppClassifierTools
{
    private static readonly FrozenSet<string> Allowed = new[]
    {
        "pegasus_case_get", "pegasus_case_search", "pegasus_whatsapp_chat_get",
        "pegasus_whatsapp_media_download", "pegasus_whatsapp_message_list",
        "pegasus_whatsapp_message_window", "pegasus_classifier_run_record",
        "pegasus_whatsapp_link_case", "pegasus_whatsapp_mark_no_case"
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool IsClassifier(ClaimsPrincipal? principal, AutomationMcpOptions options) =>
        principal is not null && !StaffGrantPrincipal.NamesStaff(principal)
        && options.IsWhatsAppClassifier(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.GetClaim(OpenIddictConstants.Claims.Subject));

    public static bool Allows(string toolName) => Allowed.Contains(toolName);
}
