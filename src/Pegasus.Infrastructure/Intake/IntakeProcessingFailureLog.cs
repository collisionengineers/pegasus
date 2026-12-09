using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Writes a Warning when queued intake processing schedules a retry after a
/// transient failure and an Error once its retry budget is spent, because the
/// Worker's Application Insights provider keeps nothing below Warning. Only
/// ids, the failure code, exception types and any HTTP status are written; the
/// exception object and its messages are provider-supplied and are not.
/// </summary>
internal sealed partial class IntakeProcessingFailureLog(
    ILogger<IntakeProcessingFailureLog> logger) : IIntakeProcessingFailureLog
{
    public void TransientFailure(
        Guid stagedReceiptId,
        Guid workItemId,
        Guid? processedReceiptId,
        int attemptCount,
        int maxAttempts,
        string failureCode,
        bool terminal,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureCode);

        var level = terminal ? LogLevel.Error : LogLevel.Warning;
        if (!logger.IsEnabled(level))
        {
            return;
        }

        var receipt = processedReceiptId?.ToString("D") ?? "none";
        var exceptionType = IntakeLogFields.TypeName(exception);
        var rootType = IntakeLogFields.RootTypeName(exception);
        var status = IntakeLogFields.HttpStatus(exception);
        if (terminal)
        {
            LogRetriesExhausted(
                logger,
                stagedReceiptId,
                workItemId,
                receipt,
                attemptCount,
                maxAttempts,
                failureCode,
                exceptionType,
                rootType,
                status);
        }
        else
        {
            LogRetryScheduled(
                logger,
                stagedReceiptId,
                workItemId,
                receipt,
                attemptCount,
                maxAttempts,
                failureCode,
                exceptionType,
                rootType,
                status);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Intake processing for staged receipt {StagedReceiptId} (work item {WorkItemId}, processed receipt {ProcessedReceiptId}) failed transiently on attempt {AttemptCount} of {MaxAttempts} ({FailureCode}): {ExceptionType}, root {RootExceptionType}, HTTP status {HttpStatus}.")]
    private static partial void LogRetryScheduled(
        ILogger logger,
        Guid stagedReceiptId,
        Guid workItemId,
        string processedReceiptId,
        int attemptCount,
        int maxAttempts,
        string failureCode,
        string exceptionType,
        string rootExceptionType,
        string httpStatus);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Intake processing for staged receipt {StagedReceiptId} (work item {WorkItemId}, processed receipt {ProcessedReceiptId}) exhausted retries on attempt {AttemptCount} of {MaxAttempts} ({FailureCode}): {ExceptionType}, root {RootExceptionType}, HTTP status {HttpStatus}.")]
    private static partial void LogRetriesExhausted(
        ILogger logger,
        Guid stagedReceiptId,
        Guid workItemId,
        string processedReceiptId,
        int attemptCount,
        int maxAttempts,
        string failureCode,
        string exceptionType,
        string rootExceptionType,
        string httpStatus);
}
