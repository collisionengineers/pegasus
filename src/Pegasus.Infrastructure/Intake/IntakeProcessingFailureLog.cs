using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;
using Pegasus.Core.Support;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Writes a Warning when queued intake processing schedules a retry after a
/// transient failure and an Error once its retry budget is spent, because the
/// Worker's Application Insights provider keeps nothing below Warning. Only
/// ids, the failure code, exception types and any HTTP status are written; the
/// exception object and its messages are provider-supplied and are not.
/// A Case-filing attempt's failure (#2656) is written the same way, once per
/// attempt with every cause it had; for it each cause's exception type and
/// message, and its root's, are written, because an attempt that failed with
/// its type alone could not be explained. The exception object is still not.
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

    public void CaseFilingFailure(
        Guid receiptId,
        Guid caseId,
        long associationVersion,
        int attempt,
        int maxAttempts,
        string failureCode,
        bool terminal,
        IReadOnlyList<CaseFilingFailureCause> causes)
    {
        ArgumentNullException.ThrowIfNull(causes);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureCode);

        var level = terminal ? LogLevel.Error : LogLevel.Warning;
        if (!logger.IsEnabled(level))
        {
            return;
        }

        var described = causes.Count == 0 ? "none" : string.Join("; ", causes.Select(Describe));
        if (terminal)
        {
            LogCaseFilingEnded(
                logger, receiptId, caseId, associationVersion, attempt, maxAttempts, failureCode, described);
        }
        else
        {
            LogCaseFilingFailed(
                logger, receiptId, caseId, associationVersion, attempt, maxAttempts, failureCode, described);
        }
    }

    /// <summary>"asset {id}: {code}", then the exception's type and message and its root's.</summary>
    private static string Describe(CaseFilingFailureCause cause)
    {
        var asset = cause.AssetId is { } assetId ? $"asset {assetId:D}: " : string.Empty;
        if (cause.Exception is not { } exception)
        {
            return $"{asset}{cause.FailureCode}";
        }

        var root = exception.GetBaseException();
        var rootDescription = ExceptionLogText.SqlErrorNumber(root) is { } sqlNumber
            ? $"root {IntakeLogFields.TypeName(root)} (SQL error {sqlNumber}): {root.Message}"
            : $"root {IntakeLogFields.TypeName(root)}: {root.Message}";
        return $"{asset}{cause.FailureCode} {IntakeLogFields.TypeName(exception)}: {exception.Message}"
            + $" ({rootDescription}, HTTP status {IntakeLogFields.HttpStatus(exception)})";
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Case filing of receipt {ReceiptId} on Case {CaseId} (association version {AssociationVersion}) failed on attempt {Attempt} of {MaxAttempts} ({FailureCode}): {Causes}.")]
    private static partial void LogCaseFilingFailed(
        ILogger logger,
        Guid receiptId,
        Guid caseId,
        long associationVersion,
        int attempt,
        int maxAttempts,
        string failureCode,
        string causes);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Case filing of receipt {ReceiptId} on Case {CaseId} (association version {AssociationVersion}) stopped on attempt {Attempt} of {MaxAttempts} ({FailureCode}): {Causes}.")]
    private static partial void LogCaseFilingEnded(
        ILogger logger,
        Guid receiptId,
        Guid caseId,
        long associationVersion,
        int attempt,
        int maxAttempts,
        string failureCode,
        string causes);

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
