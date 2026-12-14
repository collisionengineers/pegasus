using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Operations;

namespace Pegasus.IntegrationTests;

public sealed class ClassifierSweepStarterTests
{
    [Theory]
    [InlineData(HttpStatusCode.OK, ClassifierSweepStartResult.Completed)]
    [InlineData(HttpStatusCode.Conflict, ClassifierSweepStartResult.Busy)]
    [InlineData(HttpStatusCode.ServiceUnavailable, ClassifierSweepStartResult.Failed)]
    [InlineData(HttpStatusCode.Unauthorized, ClassifierSweepStartResult.Failed)]
    public async Task MapsResponsesAndAuthenticates(HttpStatusCode status, ClassifierSweepStartResult expected)
    {
        var handler = new Handler(status);
        var starter = Create(handler);
        Assert.Equal(expected, await starter.StartAsync(CancellationToken.None));
        Assert.Equal("Bearer test-secret", handler.Authorization);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AConnectionFailureDoesNotRetry()
    {
        var handler = new Handler(null);
        var starter = Create(handler);
        Assert.Equal(ClassifierSweepStartResult.Failed, await starter.StartAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AResponseTimeoutMeansRequestedWithoutRetry()
    {
        var handler = new TimeoutHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClassifierSweep:Endpoint"] = "https://classifier.example.test/api/manual-classify",
            ["ClassifierSweep:Secret"] = "test-secret"
        }).Build();
        var starter = new HttpClassifierSweepStarter(new HttpClient(handler), config, NullLogger<HttpClassifierSweepStarter>.Instance);
        Assert.Equal(ClassifierSweepStartResult.Requested, await starter.StartAsync(CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new TaskCanceledException();
        }
    }

    [Fact]
    public async Task MissingConfigurationDoesNotSendARequest()
    {
        var handler = new Handler(HttpStatusCode.OK);
        var config = new ConfigurationBuilder().Build();
        var starter = new HttpClassifierSweepStarter(new HttpClient(handler), config, NullLogger<HttpClassifierSweepStarter>.Instance);
        Assert.False(starter.IsConfigured);
        Assert.Equal(ClassifierSweepStartResult.Failed, await starter.StartAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    private static HttpClassifierSweepStarter Create(Handler handler)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ClassifierSweep:Endpoint"] = "https://classifier.example.test/api/manual-classify",
            ["ClassifierSweep:Secret"] = "test-secret"
        }).Build();
        return new(new HttpClient(handler), config, NullLogger<HttpClassifierSweepStarter>.Instance);
    }

    private sealed class Handler(HttpStatusCode? status) : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Authorization = request.Headers.Authorization?.ToString();
            if (status is null) throw new HttpRequestException();
            return Task.FromResult(new HttpResponseMessage(status.Value));
        }
    }
}
