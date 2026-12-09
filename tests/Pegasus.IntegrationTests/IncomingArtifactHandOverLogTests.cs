using System.Net;
using Microsoft.Extensions.Logging;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class IncomingArtifactHandOverLogTests
{
    [Fact]
    public void AWrappedBox404LogsTheOriginalTypeStatusAndIdsAtWarning()
    {
        var logger = new DiagnosticLogCapture<IncomingArtifactHandOverLog>();
        var log = new IncomingArtifactHandOverLog(logger);
        var occurrenceId = Guid.NewGuid();
        var receiptId = Guid.NewGuid();
        var exception = new InvalidOperationException(
            "OUTER-MARKER",
            new HttpRequestException("INNER-MARKER", null, HttpStatusCode.NotFound));

        log.HandOverUncertain(occurrenceId, receiptId, null, $"intake:{receiptId:N}:abc", exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains(occurrenceId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(receiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains($"intake:{receiptId:N}:abc", entry.Message, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status 404", entry.Message, StringComparison.Ordinal);
        foreach (var text in new[] { entry.Message, entry.Fields })
        {
            Assert.DoesNotContain("OUTER-MARKER", text, StringComparison.Ordinal);
            Assert.DoesNotContain("INNER-MARKER", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnExceptionWithNoHttpStatusLogsNone()
    {
        var logger = new DiagnosticLogCapture<IncomingArtifactHandOverLog>();
        var log = new IncomingArtifactHandOverLog(logger);

        log.HandOverUncertain(Guid.NewGuid(), null, Guid.NewGuid(), "op-key", new TimeoutException("synthetic"));

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("HTTP status none", entry.Message, StringComparison.Ordinal);
        Assert.Contains("receipt none", entry.Message, StringComparison.Ordinal);
    }
}
