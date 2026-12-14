using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Identity;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Operations;

namespace Pegasus.IntegrationTests;

public sealed class ClassifierSweepStarterTests
{
    [Theory]
    [InlineData(0, ClassifierSweepStartResult.Requested)]
    [InlineData(412, ClassifierSweepStartResult.AlreadyRequested)]
    [InlineData(403, ClassifierSweepStartResult.Failed)]
    public async Task ACreateOnlyWriteReportsItsResult(int status, ClassifierSweepStartResult expected)
    {
        var blob = new Marker(status);
        var starter = new BlobClassifierSweepStarter(blob);
        var requestedAt = DateTimeOffset.Parse("2026-12-14T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, await starter.StartAsync("staff-id", requestedAt, CancellationToken.None));
        Assert.Equal("staff-id", blob.Actor);
        Assert.Equal(requestedAt, blob.RequestedAt);
        Assert.Equal(1, blob.Calls);
    }

    [Theory]
    [InlineData("BlobAlreadyExists", ClassifierSweepStartResult.AlreadyRequested)]
    [InlineData("ContainerBeingDeleted", ClassifierSweepStartResult.Failed)]
    public async Task OnlyBlobAlreadyExistsMapsConflictToAlreadyRequested(string code, ClassifierSweepStartResult expected)
    {
        var starter = new BlobClassifierSweepStarter(new Marker(409) { ErrorCode = code });
        Assert.Equal(expected, await starter.StartAsync("staff-id", DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-3)]
    public async Task SignInAndAggregateFailuresAreReportedAsFailed(int status)
    {
        var starter = new BlobClassifierSweepStarter(new Marker(status));
        Assert.Equal(ClassifierSweepStartResult.Failed, await starter.StartAsync("staff-id", DateTimeOffset.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellationIsPropagated()
    {
        var starter = new BlobClassifierSweepStarter(new Marker(-2));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => starter.StartAsync("staff-id", DateTimeOffset.UtcNow, cancellation.Token));
    }

    [Theory]
    [InlineData("https://account.blob.core.windows.net/classifier-requests", true, true)]
    [InlineData("http://account.blob.core.windows.net/classifier-requests", true, false)]
    [InlineData("https://example.test/classifier-requests", true, false)]
    [InlineData("https://account.blob.core.windows.net/classifier-requests", false, false)]
    [InlineData(null, true, false)]
    public void ConfigurationRequiresAzureHttpsAndAnIdentity(string? endpoint, bool identity, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ClassifierSweep:ContainerUri"] = endpoint }).Build();
        var services = new ServiceCollection();
        if (identity) services.AddSingleton<TokenCredential>(new FixedCredential());
        using var provider = services.BuildServiceProvider();
        Assert.Equal(expected, new ClassifierMarkerBlob(configuration, provider).IsConfigured);
    }

    [Fact]
    public async Task BlobUploadUsesCreateOnlyCondition()
    {
        var handler = new BlobHandler();
        using var client = new HttpClient(handler);
        var options = new BlobClientOptions { Transport = new HttpClientTransport(client) };
        options.Retry.MaxRetries = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClassifierSweep:ContainerUri"] = "https://account.blob.core.windows.net/classifier-requests"
        }).Build();
        using var provider = new ServiceCollection().AddSingleton<TokenCredential>(new FixedCredential()).BuildServiceProvider();
        var marker = new ClassifierMarkerBlob(configuration, provider, options);
        await marker.CreateAsync("staff-id", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("*", handler.IfNoneMatch);
    }

    private sealed class FixedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("test-token", DateTimeOffset.UtcNow.AddHours(1));
        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class BlobHandler : HttpMessageHandler
    {
        public string? IfNoneMatch { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            IfNoneMatch = request.Headers.IfNoneMatch.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.Created);
            response.Headers.TryAddWithoutValidation("ETag", "\"v1\"");
            response.Headers.TryAddWithoutValidation("x-ms-request-id", Guid.NewGuid().ToString());
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task TimeoutIsAFailureAndDoesNotRetry()
    {
        var blob = new Marker(-1);
        var starter = new BlobClassifierSweepStarter(blob);
        Assert.Equal(ClassifierSweepStartResult.Failed, await starter.StartAsync("staff-id", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(1, blob.Calls);
    }

    [Fact]
    public async Task MissingConfigurationDoesNotWrite()
    {
        var blob = new Marker(0) { IsConfigured = false };
        var starter = new BlobClassifierSweepStarter(blob);
        Assert.Equal(ClassifierSweepStartResult.Failed, await starter.StartAsync("staff-id", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(0, blob.Calls);
    }

    private sealed class Marker(int status) : IClassifierMarkerBlob
    {
        public bool IsConfigured { get; init; } = true;
        public string? ErrorCode { get; init; }
        public string? Actor { get; private set; }
        public DateTimeOffset RequestedAt { get; private set; }
        public int Calls { get; private set; }
        public Task CreateAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken)
        {
            Calls++;
            Actor = actor;
            RequestedAt = requestedAt;
            if (status == -1) return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (status == -2) throw new AuthenticationFailedException("sign-in refused");
            if (status == -3) throw new AggregateException(new RequestFailedException(503, "unavailable"));
            if (status != 0) throw new RequestFailedException(status, "storage refused", ErrorCode ?? string.Empty, null);
            return Task.CompletedTask;
        }
    }
}
