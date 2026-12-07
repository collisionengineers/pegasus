using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

public sealed class IntakeProcessingFailureLogTests
{
    [Fact]
    public void RetryFailureLogsAWarningNamingTheStagedReceiptWorkItemAttemptAndExceptionCause()
    {
        var logger = new RecordingLogger<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var inner = new TimeoutException("Connection pool timeout expired.");
        var exception = new IntakeDependencyUnavailableException("Database read failed.", inner);

        failureLog.TransientFailure(
            stagedReceiptId,
            workItemId,
            attemptCount: 1,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: false,
            exception: exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Same(exception, entry.Exception);
        Assert.Contains(stagedReceiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(workItemId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains("attempt 1 of 5", entry.Message, StringComparison.Ordinal);
        Assert.Contains("intake_processing_failure", entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IntakeDependencyUnavailableException), entry.Message, StringComparison.Ordinal);
        Assert.Contains("Database read failed.", entry.Message, StringComparison.Ordinal);
        Assert.Contains("TimeoutException: Connection pool timeout expired.", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExhaustedFailureLogsAnErrorWithNoInnerCauseWhenExceptionStandsAlone()
    {
        var logger = new RecordingLogger<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var exception = new IntakeVersionConflictException();

        failureLog.TransientFailure(
            stagedReceiptId,
            workItemId,
            attemptCount: 5,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: true,
            exception: exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(exception, entry.Exception);
        Assert.Contains(stagedReceiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains("attempt 5 of 5", entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IntakeVersionConflictException), entry.Message, StringComparison.Ordinal);
        Assert.Contains("Inner cause: none", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InfrastructureRegistrationsProvideTheIntakeProcessingFailureLog()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPegasusInfrastructure(
            (_, options) => options.UseSqlServer(
                "Server=(localdb)\\MSSQLLocalDB;Database=Pegasus_FailureLogComposition;" +
                "Integrated Security=true;Encrypt=false"));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var resolved = provider.GetRequiredService<IIntakeProcessingFailureLog>();

        Assert.IsType<IntakeProcessingFailureLog>(resolved);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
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
