using System.Net;
using System.Net.Sockets;

namespace Pegasus.Web.Authentication;

/// <summary>
/// The network address a sign-in came from, for its security log entry: the
/// address the host resolved for the connection (in production, the caller
/// the App Service front end forwards). An IPv4 caller reads as IPv4 and a
/// link-local scope is dropped, so the text never exceeds the 45 characters
/// the security log keeps. Absent when the host has no address for the
/// connection.
/// </summary>
internal static class SignInClientAddress
{
    public static string? From(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var address = context.Connection.RemoteIpAddress;
        if (address is null)
        {
            return null;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        else if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0)
        {
            address = new IPAddress(address.GetAddressBytes());
        }

        return address.ToString();
    }
}
