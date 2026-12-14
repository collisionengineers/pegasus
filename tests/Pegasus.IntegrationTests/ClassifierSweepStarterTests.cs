using Azure;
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
        public string? Actor { get; private set; }
        public DateTimeOffset RequestedAt { get; private set; }
        public int Calls { get; private set; }
        public Task CreateAsync(string actor, DateTimeOffset requestedAt, CancellationToken cancellationToken)
        {
            Calls++;
            Actor = actor;
            RequestedAt = requestedAt;
            if (status == -1) throw new OperationCanceledException();
            if (status != 0) throw new RequestFailedException(status, "storage refused");
            return Task.CompletedTask;
        }
    }
}
