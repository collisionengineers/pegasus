using Microsoft.Extensions.Logging;
using Pegasus.Core.Operations;

namespace Pegasus.Infrastructure.Email;

/// <summary>
/// The one log line a staff send that stopped before it left, or was refused
/// for its content, writes: the operation shows as failed to staff, so what
/// stopped it is kept here once. Nothing was sent.
/// </summary>
internal static partial class StaffMailPreSendLog
{
    public static StaffMailPreSendFaultLog Writer(ILogger logger) =>
        (operation, failureCode, fault) =>
        {
            var stage = operation.AttemptStage?.ToString() ?? "none";
            Stopped(logger, operation.Id, operation.ApprovedMailboxId, operation.Purpose, stage, failureCode, fault);
        };

    public static StaffMailContentRefusalLog ContentRefusalWriter(ILogger logger) =>
        (operation, attachmentCount, attachmentBytes, encodedLimit, fault) =>
            ContentRefused(logger, operation.Id, operation.ApprovedMailboxId, operation.Purpose,
                operation.ContextId, attachmentCount, attachmentBytes, encodedLimit, fault);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Staff mail operation {OperationId} from mailbox {MailboxId} ({Purpose}) for {ContextId} was refused for its content: {AttachmentCount} attachments, {AttachmentBytes} bytes, against a limit of {EncodedLimit} encoded bytes; nothing was sent.")]
    private static partial void ContentRefused(
        ILogger logger, Guid operationId, Guid mailboxId, StaffMailPurpose purpose, Guid contextId,
        int attachmentCount, long attachmentBytes, long? encodedLimit, Exception fault);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Staff mail operation {OperationId} from mailbox {MailboxId} ({Purpose}) stopped before it was sent, at step {Stage} ({FailureCode}); nothing was sent.")]
    private static partial void Stopped(
        ILogger logger, Guid operationId, Guid mailboxId, StaffMailPurpose purpose, string stage,
        string failureCode, Exception fault);
}
