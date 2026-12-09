using System.Net;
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
    public void RetryFailureLogsIdsFailureCodeTypesAndStatusButNeitherMessageNorExceptionObject()
    {
        var logger = new DiagnosticLogCapture<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var processedReceiptId = Guid.NewGuid();
        var inner = new HttpRequestException("INNER-MARKER", null, HttpStatusCode.NotFound);
        var exception = new IntakeDependencyUnavailableException("OUTER-MARKER", inner);

        failureLog.TransientFailure(
            stagedReceiptId,
            workItemId,
            processedReceiptId,
            attemptCount: 1,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: false,
            exception: exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        foreach (var text in new[] { entry.Message, entry.Fields })
        {
            Assert.DoesNotContain("OUTER-MARKER", text, StringComparison.Ordinal);
            Assert.DoesNotContain("INNER-MARKER", text, StringComparison.Ordinal);
        }

        Assert.Contains(stagedReceiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(workItemId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(processedReceiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains("attempt 1 of 5", entry.Message, StringComparison.Ordinal);
        Assert.Contains("intake_processing_failure", entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IntakeDependencyUnavailableException), entry.Message, StringComparison.Ordinal);
        Assert.Contains("System.Net.Http.HttpRequestException", entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status 404", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExhaustedFailureLogsAnErrorWithNoExceptionObjectAndNoProcessedReceiptWhenUnknown()
    {
        var logger = new DiagnosticLogCapture<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var stagedReceiptId = Guid.NewGuid();
        var workItemId = Guid.NewGuid();
        var exception = new IntakeVersionConflictException();

        failureLog.TransientFailure(
            stagedReceiptId,
            workItemId,
            processedReceiptId: null,
            attemptCount: 5,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: true,
            exception: exception);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains(stagedReceiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains("attempt 5 of 5", entry.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IntakeVersionConflictException), entry.Message, StringComparison.Ordinal);
        Assert.Contains("processed receipt none", entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status none", entry.Message, StringComparison.Ordinal);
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
}
