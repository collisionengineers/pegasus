using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Pegasus.Core.ReleaseNotes;

namespace Pegasus.Worker;

/// <summary>
/// The Worker's running build, anonymous like the Web App's
/// <c>/diagnostics/version</c>: the release reads it back after it publishes
/// the package. It is not one of the Worker's triggers that the Disabled
/// settings hold back.
/// </summary>
public sealed class DiagnosticsVersionFunction
{
    private readonly ApplicationBuild _build = ApplicationBuild.Of(typeof(DiagnosticsVersionFunction).Assembly);

    [Function(nameof(DiagnosticsVersionFunction))]
    public async Task<HttpResponseData> RunAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "diagnostics/version")] HttpRequestData request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var response = request.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await response.WriteBytesAsync(JsonSerializer.SerializeToUtf8Bytes(
            new { version = _build.Version, sourceSha = _build.SourceSha }));
        return response;
    }
}
