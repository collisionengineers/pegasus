using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Intake;

/// <summary>
/// Writes a Warning naming the original exception type and any HTTP status of
/// a holding hand-over left uncertain, because the caller that reports the
/// unconfirmed state replaces the exception with a generic one. Only ids, the
/// exception types and the status are written; the exception object, its
/// message, file names and content are not.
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

        LogHandOverUncertain(
            logger,
            occurrenceId,
            intakeReceiptId?.ToString("D") ?? "none",
            caseId?.ToString("D") ?? "none",
            operationKey,
            IntakeLogFields.TypeName(exception),
            IntakeLogFields.RootTypeName(exception),
            IntakeLogFields.HttpStatus(exception));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Holding hand-over for occurrence {OccurrenceId} (receipt {IntakeReceiptId}, case {CaseId}, operation {OperationKey}) is unconfirmed and stored as Unknown: {ExceptionType}, root {RootExceptionType}, HTTP status {HttpStatus}.")]
    private static partial void LogHandOverUncertain(
        ILogger logger,
        Guid occurrenceId,
        string intakeReceiptId,
        string caseId,
        string operationKey,
        string exceptionType,
        string rootExceptionType,
        string httpStatus);
}
