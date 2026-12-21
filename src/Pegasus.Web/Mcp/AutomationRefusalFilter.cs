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
                return Refused(request.Params?.Name, exception.Message);
            }
            catch (ArgumentException exception) when (IsMissingArgument(exception))
            {
                // The SDK's own binder, before any tool runs: a caller that left out a required
                // argument is told which one, in the SDK's words.
                return Refused(
                    request.Params?.Name,
                    exception.Message.Replace(" (Parameter 'arguments')", string.Empty, StringComparison.Ordinal));
            }
        };

    private static CallToolResult Refused(string? tool, string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = $"An error occurred invoking '{tool}': {message}" }]
    };

    internal static bool IsMissingArgument(ArgumentException exception) =>
        exception.ParamName == "arguments"
        && exception.Message.StartsWith(
            "The arguments dictionary is missing a value for the required parameter",
            StringComparison.Ordinal);

    internal static bool IsRefusal(McpException exception) =>
        exception is not AutomationFaultException and not McpProtocolException;
}
