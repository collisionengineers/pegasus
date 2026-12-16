using Microsoft.Extensions.Logging;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Email;

/// <summary>
/// The one log line a staff send that stopped before it left writes: the
/// operation shows as failed to staff, so the fault that stopped it is kept
/// here once, with the step it stopped at. Nothing was sent.
/// </summary>
internal static partial class StaffMailPreSendLog
{
    public static StaffMailPreSendFaultLog Writer(ILogger logger) =>
        (operation, failureCode, fault) =>
        {
            var stage = operation.AttemptStage?.ToString() ?? "none";
            Stopped(logger, operation.Id, operation.ApprovedMailboxId, operation.Purpose, stage, failureCode, fault);
        };

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Staff mail operation {OperationId} from mailbox {MailboxId} ({Purpose}) stopped before it was sent, at step {Stage} ({FailureCode}); nothing was sent.")]
    private static partial void Stopped(
        ILogger logger, Guid operationId, Guid mailboxId, StaffMailPurpose purpose, string stage,
        string failureCode, Exception fault);
}
