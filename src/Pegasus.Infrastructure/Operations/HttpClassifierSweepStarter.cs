using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Operations;

internal sealed partial class HttpClassifierSweepStarter(
    HttpClient httpClient, IConfiguration configuration, ILogger<HttpClassifierSweepStarter> logger) : IClassifierSweepStarter
{
    private static readonly TimeSpan ResponseWait = TimeSpan.FromSeconds(10);
    private string? Endpoint => configuration["ClassifierSweep:Endpoint"];
    private string? Secret => configuration["ClassifierSweep:Secret"];
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Endpoint) && !string.IsNullOrWhiteSpace(Secret)
        && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    public async Task<ClassifierSweepStartResult> StartAsync(CancellationToken cancellationToken)
    {
        if (!IsConfigured) return ClassifierSweepStartResult.Failed;
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ResponseWait);
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => ClassifierSweepStartResult.Completed,
                HttpStatusCode.Conflict => ClassifierSweepStartResult.Busy,
                _ => ClassifierSweepStartResult.Failed
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ClassifierSweepStartResult.Requested;
        }
        catch (HttpRequestException)
        {
            return ClassifierSweepStartResult.Failed;
        }
    }

    public void RecordAttempt(string actor, ClassifierSweepStartResult result) => LogAttempt(logger, actor, result);

    [LoggerMessage(Level = LogLevel.Information, Message = "Classifier sweep requested by {Actor}; outcome {Outcome}")]
    private static partial void LogAttempt(ILogger logger, string actor, ClassifierSweepStartResult outcome);
}
