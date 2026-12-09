using System.Net;
using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Writes a Warning naming the original exception type and any HTTP status of
/// a holding hand-over left uncertain, because the caller that reports the
/// unconfirmed state replaces the exception with a generic one. Only ids, the
/// exception type and the status are written; no message, file name or content.
/// </summary>
internal sealed partial class IncomingArtifactHandOverLog(
    ILogger<IncomingArtifactHandOverLog> logger) : IIncomingArtifactHandOverLog
{
    public void HandOverUncertain(
        Guid occurrenceId,
        Guid? intakeReceiptId,
        Guid? caseId,
        string operationKey,
        Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);

        if (!logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        var baseException = exception.GetBaseException();
        LogHandOverUncertain(
            logger,
            exception,
            occurrenceId,
            intakeReceiptId?.ToString("D") ?? "none",
            caseId?.ToString("D") ?? "none",
            operationKey,
            TypeName(exception),
            TypeName(baseException),
            HttpStatus(exception));
    }

    private static string TypeName(Exception exception) =>
        exception.GetType().FullName ?? exception.GetType().Name;

    private static string HttpStatus(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: HttpStatusCode status })
            {
                return $"{(int)status}";
            }
        }

        return "none";
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Holding hand-over for occurrence {OccurrenceId} (receipt {IntakeReceiptId}, case {CaseId}, operation {OperationKey}) is unconfirmed and stored as Unknown: {ExceptionType}, root {RootExceptionType}, HTTP status {HttpStatus}.")]
    private static partial void LogHandOverUncertain(
        ILogger logger,
        Exception exception,
        Guid occurrenceId,
        string intakeReceiptId,
        string caseId,
        string operationKey,
        string exceptionType,
        string rootExceptionType,
        string httpStatus);
}
