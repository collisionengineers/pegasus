using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Pegasus.Web.Mcp;

/// <summary>
/// A refusal a tool throws is the caller's to read. The SDK logs a tool's thrown
/// <see cref="McpException"/> at Error before it answers it, which put every wrong name and stale
/// version into the web console's exception lines (production, 12 to 20 December 2026). This
/// filter answers the refusal itself with the SDK's own error result for the tool, so no
/// exception is logged for it (the SDK logs a returned error result below Error). A fault
/// (<see cref="AutomationFaultException"/>), a protocol error and every other exception reach
/// the SDK unchanged and stay at Error with their cause.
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
