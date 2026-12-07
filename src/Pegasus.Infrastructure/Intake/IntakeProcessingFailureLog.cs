using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Writes a Warning when queued intake processing schedules a retry after a
/// transient failure and an Error once its retry budget is spent, because the
/// Worker's Application Insights provider keeps nothing below Warning.
/// </summary>
internal sealed partial class IntakeProcessingFailureLog(
    ILogger<IntakeProcessingFailureLog> logger) : IIntakeProcessingFailureLog
{
    public void TransientFailure(
        Guid stagedReceiptId,
        Guid workItemId,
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

        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        var baseException = exception.GetBaseException();
        var innerCause = ReferenceEquals(baseException, exception)
            ? "none"
            : $"{baseException.GetType().FullName ?? baseException.GetType().Name}: {baseException.Message}";
        if (terminal)
        {
            LogRetriesExhausted(
                logger,
                exception,
                stagedReceiptId,
                workItemId,
                attemptCount,
                maxAttempts,
                failureCode,
                exceptionType,
                exception.Message,
                innerCause);
        }
        else
        {
            LogRetryScheduled(
                logger,
                exception,
                stagedReceiptId,
                workItemId,
                attemptCount,
                maxAttempts,
                failureCode,
                exceptionType,
                exception.Message,
                innerCause);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Intake processing for staged receipt {StagedReceiptId} (work item {WorkItemId}) failed transiently on attempt {AttemptCount} of {MaxAttempts} ({FailureCode}): {ExceptionType}: {ExceptionMessage}. Inner cause: {InnerCause}.")]
    private static partial void LogRetryScheduled(
        ILogger logger,
        Exception exception,
        Guid stagedReceiptId,
        Guid workItemId,
        int attemptCount,
        int maxAttempts,
        string failureCode,
        string exceptionType,
        string exceptionMessage,
        string innerCause);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Intake processing for staged receipt {StagedReceiptId} (work item {WorkItemId}) exhausted retries on attempt {AttemptCount} of {MaxAttempts} ({FailureCode}): {ExceptionType}: {ExceptionMessage}. Inner cause: {InnerCause}.")]
    private static partial void LogRetriesExhausted(
        ILogger logger,
        Exception exception,
        Guid stagedReceiptId,
        Guid workItemId,
        int attemptCount,
        int maxAttempts,
        string failureCode,
        string exceptionType,
        string exceptionMessage,
        string innerCause);
}
