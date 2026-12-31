using System.Security.Claims;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Extensions;
using Pegasus.Core.PrincipalApi;

namespace Pegasus.Web.PrincipalApi;

/// <summary>
/// Records every call the surface answers for an accepted credential,
/// whatever the answer. Request telemetry cannot: it is sampled, kept for 31
/// days and names no Principal.
/// </summary>
internal static partial class PrincipalApiCallRecord
{
    /// <summary>
    /// Wired outside <see cref="PrincipalApiSurface.UsePrincipalApiFaults"/>,
    /// so a fault is recorded with the status its caller was given. The
    /// record is written before the response completes, and not under the
    /// request's own cancellation, so a caller that hangs up is still
    /// recorded.
    /// </summary>
    public static void UsePrincipalApiCallRecord(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseWhen(
            context => PrincipalApiSurface.IsSurfacePath(context.Request.Path),
            branch => branch.Use(async (context, next) =>
            {
                var timeProvider = context.RequestServices.GetRequiredService<TimeProvider>();
                var calledAtUtc = timeProvider.GetUtcNow();
                var started = timeProvider.GetTimestamp();
                // Read before anything handles the request: what was asked
                // for, a wrong reference included.
                var requestTarget = context.Request.GetEncodedPathAndQuery();
                try
                {
                    await next(context);
                }
                finally
                {
                    await RecordAsync(context, calledAtUtc, requestTarget, timeProvider.GetElapsedTime(started));
                }
            }));
    }

    private static async Task RecordAsync(
        HttpContext context, DateTimeOffset calledAtUtc, string requestTarget, TimeSpan duration)
    {
        // Present only on a ticket the Principal API's own handler built.
        if (context.User.FindFirstValue(PrincipalApi.KeyIdClaim) is null)
        {
            return;
        }

        try
        {
            var credential = PrincipalApiAuthenticationHandler.ReadCredential(context.User);
            await context.RequestServices.GetRequiredService<IPrincipalApiCallWriter>().AppendAsync(
                new(
                    credential.PrincipalId,
                    credential.KeyId,
                    calledAtUtc,
                    $"{context.Request.Method} {RoutePattern(context)}",
                    requestTarget,
                    context.Response.StatusCode,
                    duration),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The call has been answered, and a submission kept: a record that
            // cannot be written must not turn that answer into a failure.
            LogNotRecorded(
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(PrincipalApiCallRecord)),
                exception);
        }
    }

    /// <summary>
    /// The route's pattern, which names the kind of call whatever was asked
    /// for. The exception handler clears the endpoint of a request that
    /// faulted and keeps it on its feature.
    /// </summary>
    private static string? RoutePattern(HttpContext context) =>
        ((context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint) as RouteEndpoint)
            ?.RoutePattern.RawText?.TrimEnd('/');

    [LoggerMessage(Level = LogLevel.Error, Message = "A Principal API call was answered but could not be recorded")]
    private static partial void LogNotRecorded(ILogger logger, Exception exception);
}
