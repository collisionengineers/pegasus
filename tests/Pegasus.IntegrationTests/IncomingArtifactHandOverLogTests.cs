using System.Net;
using Microsoft.Extensions.Logging;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class IncomingArtifactHandOverLogTests
{
    [Fact]
    public void AWrappedBox404LogsTheOriginalTypeStatusAndIdsAtWarning()
    {
        var logger = new RecordingLogger();
        var log = new IncomingArtifactHandOverLog(logger);
        var occurrenceId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var exception = new InvalidOperationException(
            "synthetic wrapper",
            new HttpRequestException("synthetic not found", null, HttpStatusCode.NotFound));

        log.HandOverUncertain(occurrenceId, receiptId, null, $"intake:{receiptId:N}:abc", exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Same(exception, entry.Exception);
        Assert.Contains(occurrenceId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(receiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains($"intake:{receiptId:N}:abc", entry.Message, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status 404", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExceptionWithNoHttpStatusLogsNone()
    {
        var logger = new RecordingLogger();
        var log = new IncomingArtifactHandOverLog(logger);

        log.HandOverUncertain(Guid.NewGuid(), null, Guid.NewGuid(), "op-key", new TimeoutException("synthetic"));

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("HTTP status none", entry.Message, StringComparison.Ordinal);
        Assert.Contains("receipt none", entry.Message, StringComparison.Ordinal);
    }

    private sealed class RecordingLogger : ILogger<IncomingArtifactHandOverLog>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
