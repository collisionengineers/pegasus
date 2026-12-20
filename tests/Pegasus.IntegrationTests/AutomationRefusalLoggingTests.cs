using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Documents;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A refusal a tool throws is answered to the caller as an error result and the SDK is not left
/// to log it at Error (it logs a thrown McpException there; production's console carried dozens
/// of them between 12 and 20 December 2026). A fault is the opposite: the caller reads a fixed
/// sentence and the Error log carries the cause.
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
            Assert.Contains("The lifecycle-state filter is not recognized:", text, StringComparison.Ordinal);
            Assert.Contains("NotReady", text, StringComparison.Ordinal);
            Assert.Contains("SourceEmailUnlinked", text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(logs.Errors, entry => entry.Contains("pegasus_case_search", StringComparison.Ordinal));

        // A required argument left out is refused in the SDK's words, naming it, and is not logged at Error either.
        using (var response = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_case_get", new { })))
        {
            // The helper returns the result as JSON, which escapes the apostrophes; read the refusal's own text.
            using var refusal = System.Text.Json.JsonDocument.Parse(await ReadErrorTextAsync(response));
            Assert.Contains(
                "missing a value for the required parameter 'caseId'",
                refusal.RootElement.GetProperty("content")[0].GetProperty("text").GetString(),
                StringComparison.Ordinal);
        }

        Assert.DoesNotContain(logs.Errors, entry => entry.Contains("pegasus_case_get", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFaultAnswersTheFixedSentenceAndLogsTheCauseAtError()
    {
        var logs = new ErrorCapture();
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory)
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IAddCaseDocument>();
                    services.AddSingleton<IAddCaseDocument>(new ThrowingDocumentStore());
                });
            });
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, "automation.documents");

        using (var response = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_document_add", new
        {
            caseId = Guid.NewGuid(),
            fileName = "report.pdf",
            mediaType = "application/pdf",
            contentBase64 = Convert.ToBase64String("a document"u8.ToArray()),
            semanticRole = "Other",
            expectedCaseVersion = 4,
            editLeaseToken = new string('c', 64),
            operationKey = "mcp:document-add-fault"
        })))
        {
            var text = await ReadErrorTextAsync(response);
            Assert.Contains("The automation action failed.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("sql timed out", text, StringComparison.Ordinal);
        }

        Assert.Single(
            logs.Errors,
            entry => entry.Contains("pegasus_document_add", StringComparison.Ordinal)
                && entry.Contains("sql timed out", StringComparison.Ordinal));
    }

    private sealed class ThrowingDocumentStore : IAddCaseDocument
    {
        Task<AddCaseDocumentResult?> IAddCaseDocument.FindReplayAsync(
            AddCaseDocumentCommand command, CancellationToken cancellationToken) =>
            Task.FromResult<AddCaseDocumentResult?>(null);

        public Task<AddCaseDocumentResult> ExecuteAsync(
            AddCaseDocumentCommand command,
            CancellationToken cancellationToken = default) =>
            throw new TimeoutException("sql timed out");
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
