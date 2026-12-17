namespace Pegasus.Web.Pages.Mail;

/// <summary>
/// The one log line both composers write when the provider refuses a staff
/// send. The failure code is the engine's; no provider response body is logged.
/// </summary>
internal static partial class StaffMailSendLog
{
    /// <summary>
    /// A send the provider or a rule refused. A stop before the send that is
    /// not a refusal was logged once by the engine's host with its fault, so it
    /// is not logged here again.
    /// </summary>
    public static void Refused(ILogger logger, Guid operationId, Guid mailboxId, string? failureCode)
    {
        if (!Pegasus.Core.Operations.StaffMailFailureCodes.IsPreSendStop(failureCode))
        {
            LogRefused(logger, operationId, mailboxId, failureCode);
        }
    }

    [LoggerMessage(
        EventId = 7401,
        Level = LogLevel.Warning,
        Message = "Staff mail operation {OperationId} from mailbox {MailboxId} was refused: {FailureCode}.")]
    private static partial void LogRefused(ILogger logger, Guid operationId, Guid mailboxId, string? failureCode);

    /// <summary>
    /// A send the engine recorded Unknown, which the page now shows in place
    /// rather than letting it reach the error page: the provider's
    /// fault is logged in full, as the host logged it before.
    /// </summary>
    [LoggerMessage(
        EventId = 7402,
        Level = LogLevel.Error,
        Message = "Staff mail operation {OperationId} from mailbox {MailboxId} has an unknown provider outcome.")]
    public static partial void OutcomeUnknown(
        ILogger logger, Guid operationId, Guid mailboxId, Exception exception);
}
