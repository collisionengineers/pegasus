using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A refusal a tool throws is answered to the caller and is not an exception to alarm on: the
/// SDK logs a tool's thrown McpException at Error, and production's exception alert fired on
/// wrong state names and stale versions (12 to 20 December 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationRefusalLoggingTests
{
    [Fact]
    public async Task ARefusedToolCallNamesTheAcceptedValuesAndLogsNothingAtError()
    {
        var logs = new ErrorCapture();
        using var factory = new IntakeWebApplicationFactory();
        using var mcpFactory = WithAutomationMcp(factory)
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(logs)));
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_search", new { state = "Closed" })))
        {
            var text = await ReadErrorTextAsync(response);
            Assert.Contains("The lifecycle-state filter is not recognized.", text, StringComparison.Ordinal);
            Assert.Contains("NotReady", text, StringComparison.Ordinal);
            Assert.Contains("SourceEmailUnlinked", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(logs.Errors, entry => entry.Contains("pegasus_case_search", StringComparison.Ordinal));
    }

    private sealed class ErrorCapture : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> errors = new();

        public IReadOnlyList<string> Errors => [.. errors];

        public ILogger CreateLogger(string categoryName) => new Capture(errors);

        public void Dispose()
        {
        }

        private sealed class Capture(ConcurrentQueue<string> errors) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Error)
                {
                    errors.Enqueue(formatter(state, exception) + " " + exception);
                }
            }
        }
    }
}
