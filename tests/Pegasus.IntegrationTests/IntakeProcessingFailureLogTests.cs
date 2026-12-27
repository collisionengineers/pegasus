using System.Net;
using System.Reflection;
using Microsoft.Data.SqlClient;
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

    /// <summary>
    /// A failed Case-filing attempt is one event naming the receipt, Case,
    /// association version, attempt and code, and every cause's exception type
    /// and message with its root's, but never the exception object (#2656).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CaseFilingFailureIncludesTypeAndMessage(bool terminal)
    {
        var logger = new DiagnosticLogCapture<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var receiptId = Guid.NewGuid();
        var caseId = Guid.NewGuid();
        var firstAsset = Guid.NewGuid();
        var secondAsset = Guid.NewGuid();
        var root = new HttpRequestException("ROOT-MARKER", null, HttpStatusCode.ServiceUnavailable);
        var conflict = new IntakeDependencyUnavailableException("OUTER-MARKER", root);
        var missing = new FileNotFoundException("MISSING-MARKER");

        failureLog.CaseFilingFailure(
            receiptId,
            caseId,
            associationVersion: 7,
            attempt: terminal ? 5 : 2,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: terminal,
            causes:
            [
                new(null, "intake_processing_failure", conflict),
                new(firstAsset, "artifact_read_failure", missing),
                new(secondAsset, "artifact_integrity_failure", null)
            ]);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(terminal ? LogLevel.Error : LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains(receiptId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains(caseId.ToString("D"), entry.Message, StringComparison.Ordinal);
        Assert.Contains("association version 7", entry.Message, StringComparison.Ordinal);
        Assert.Contains(terminal ? "attempt 5 of 5" : "attempt 2 of 5", entry.Message, StringComparison.Ordinal);
        Assert.Contains("(intake_processing_failure)", entry.Message, StringComparison.Ordinal);
        Assert.Contains(
            $"{typeof(IntakeDependencyUnavailableException).FullName}: OUTER-MARKER",
            entry.Message, StringComparison.Ordinal);
        Assert.Contains("root System.Net.Http.HttpRequestException: ROOT-MARKER", entry.Message, StringComparison.Ordinal);
        Assert.Contains("HTTP status 503", entry.Message, StringComparison.Ordinal);
        Assert.Contains(
            $"asset {firstAsset:D}: artifact_read_failure System.IO.FileNotFoundException: MISSING-MARKER",
            entry.Message, StringComparison.Ordinal);
        Assert.Contains($"asset {secondAsset:D}: artifact_integrity_failure", entry.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A Case-filing attempt whose save failed names the wrapped SQL error's
    /// number and message once, still with no exception object.
    /// </summary>
    [Fact]
    public void CaseFilingFailureNamesTheInnerSqlErrorNumberAndMessageOnce()
    {
        var logger = new DiagnosticLogCapture<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);
        var sql = Sql(2627, "Cannot insert duplicate key row in object 'dbo.Cases'.");
        var save = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            sql);

        failureLog.CaseFilingFailure(
            Guid.NewGuid(),
            Guid.NewGuid(),
            associationVersion: 1,
            attempt: 1,
            maxAttempts: 5,
            failureCode: "intake_processing_failure",
            terminal: true,
            causes: [new(null, "intake_processing_failure", save)]);

        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
        Assert.Contains("SQL error 2627", entry.Message, StringComparison.Ordinal);
        Assert.Contains(
            "root Microsoft.Data.SqlClient.SqlException (SQL error 2627): Cannot insert duplicate key row in object 'dbo.Cases'.",
            entry.Message,
            StringComparison.Ordinal);
        Assert.Equal(
            1,
            entry.Message.Split("Cannot insert duplicate key row in object 'dbo.Cases'.").Length - 1);
    }

    [Fact]
    public void CaseFilingFailureWithNoCauseSaysNone()
    {
        var logger = new DiagnosticLogCapture<IntakeProcessingFailureLog>();
        var failureLog = new IntakeProcessingFailureLog(logger);

        failureLog.CaseFilingFailure(
            Guid.NewGuid(), Guid.NewGuid(), 1, 1, 5, "case_custody_failed", true, []);

        var entry = Assert.Single(logger.Entries);
        Assert.EndsWith("(case_custody_failed): none.", entry.Message, StringComparison.Ordinal);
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

    private static SqlException Sql(int number, string message)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type[] errorParameters =
            [typeof(int), typeof(byte), typeof(byte), typeof(string), typeof(string), typeof(string), typeof(int), typeof(Exception)];
        var error = typeof(SqlError).GetConstructor(all, binder: null, errorParameters, modifiers: null)!
            .Invoke([number, (byte)0, (byte)0, "server", message, string.Empty, 1, null]);
        var errors = typeof(SqlErrorCollection).GetConstructor(all, binder: null, Type.EmptyTypes, modifiers: null)!
            .Invoke([]);
        typeof(SqlErrorCollection).GetMethod("Add", all, [typeof(SqlError)])!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException)
            .GetMethod("CreateException", all, [typeof(SqlErrorCollection), typeof(string), typeof(Guid), typeof(Exception)])!
            .Invoke(null, [errors, "16.0.0", Guid.NewGuid(), null])!;
    }
}
