using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Pegasus.Web.Mcp;

/// <summary>
/// A refusal the tools throw is the caller's to read, not a fault to alarm on. The SDK logs a
/// tool's thrown <see cref="McpException"/> at Error before it answers it, so a wrong state name
/// or a stale version raised the exception alert (production, 12 to 20 December 2026: dozens of
/// refusals logged as unhandled exceptions). This filter answers the refusal itself, as the SDK
/// does (an error result that names the tool), so nothing is logged; a fault
/// (<see cref="AutomationFaultException"/>), a protocol error and every other exception reach the
/// SDK unchanged and stay at Error.
/// </summary>
internal static class AutomationRefusalFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            try
            {
                return await next(request, cancellationToken);
            }
            catch (McpException exception) when (IsRefusal(exception))
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"An error occurred invoking '{request.Params?.Name}': {exception.Message}" }]
                };
            }
        };

    internal static bool IsRefusal(McpException exception) =>
        exception is not AutomationFaultException and not McpProtocolException;
}
