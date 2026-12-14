using System.Text.Json;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Operations;

internal interface IClassifierMarkerBlob
{
    bool IsConfigured { get; }
    Task CreateAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken);
}

internal sealed class ClassifierMarkerBlob(IConfiguration configuration, IServiceProvider services, BlobClientOptions? options = null) : IClassifierMarkerBlob
{
    private string? ContainerUri => configuration["ClassifierSweep:ContainerUri"];
    public bool IsConfigured => Uri.TryCreate(ContainerUri, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.EndsWith(".blob.core.windows.net", StringComparison.OrdinalIgnoreCase)
        && services.GetService(typeof(TokenCredential)) is TokenCredential;

    public async Task CreateAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        var credential = (TokenCredential)services.GetService(typeof(TokenCredential))!;
        var container = new BlobContainerClient(new Uri(ContainerUri!), credential, options);
        using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new { actor, requestedAt }));
        await container.GetBlobClient("sweep-requested").UploadAsync(content,
            new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } }, cancellationToken);
    }
}

internal sealed class BlobClassifierSweepStarter(IClassifierMarkerBlob marker) : IClassifierSweepStarter
{
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);
    public bool IsConfigured => marker.IsConfigured;

    public async Task<ClassifierSweepStartResult> StartAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return ClassifierSweepStartResult.Failed;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WriteTimeout);
        try
        {
            await marker.CreateAsync(actor, requestedAt, timeout.Token);
            return ClassifierSweepStartResult.Requested;
        }
        catch (Exception error) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The classifier request was canceled.", error, cancellationToken);
        }
        catch (RequestFailedException exception) when (!cancellationToken.IsCancellationRequested && (exception.Status == 412 || (exception.Status == 409 && exception.ErrorCode == "BlobAlreadyExists")))
        {
            return ClassifierSweepStartResult.AlreadyRequested;
        }
        catch (RequestFailedException) when (!cancellationToken.IsCancellationRequested) { return ClassifierSweepStartResult.Failed; }
        catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested) { return ClassifierSweepStartResult.Failed; }
        catch (AuthenticationFailedException) when (!cancellationToken.IsCancellationRequested) { return ClassifierSweepStartResult.Failed; }
        catch (AggregateException) when (!cancellationToken.IsCancellationRequested) { return ClassifierSweepStartResult.Failed; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return ClassifierSweepStartResult.Failed; }
    }
}

internal sealed partial class ClassifierSweepLog(ILogger<ClassifierSweepLog> logger) : IClassifierSweepLog
{
    public void Requested(string actor, ClassifierSweepStartResult result) => LogAttempt(logger, actor, result);
    [LoggerMessage(Level = LogLevel.Information, Message = "Classifier sweep requested by {Actor}; outcome {Outcome}")]
    private static partial void LogAttempt(ILogger logger, string actor, ClassifierSweepStartResult outcome);
}
