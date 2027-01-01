using System.ComponentModel;
using ModelContextProtocol.Server;
using Pegasus.Core.Operations;

namespace Pegasus.Web.Mcp;

/// <summary>
/// The time the member of staff's last rundown of one approved mailbox or of
/// WhatsApp covered up to (<see cref="StaffRundowns"/>). It is a reading aid of
/// their own and no case work, so a success writes no history row and only a
/// refusal is appended. The call takes the scope its source is read under.
/// </summary>
[McpServerToolType]
internal sealed class RundownMcpTools(
    StaffRundowns rundowns,
    AutomationActorResolver resolver,
    AutomationMcpAuditor auditor)
{
    private const string AuditAggregate = "rundown";

    private const string SourceText = "whatsapp, or the address of an approved mailbox that Receives.";

    [McpServerTool(
        Name = "pegasus_rundown_get",
        Title = "Get the last rundown's time",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Where your own rundown of one source stands. coveredToUtc is the time your last rundown of it covered up to and recordedAtUtc is when that was recorded; both are null until one is recorded. windowEndUtc is the latest time a rundown read now may cover up to: five minutes before this call, because a message can become readable a little after the time Pegasus kept it. Read the messages kept after coveredToUtc and up to windowEndUtc with retainedAfterUtc and retainedUntilUtc on pegasus_mail_list or pegasus_whatsapp_message_list. For a mailbox, mailboxLastReadAtUtc is when Pegasus last finished reading that mailbox and mailboxReadFailed is true when its last read failed; for whatsapp they are null and false.")]
    public async Task<StaffRundown> GetAsync(
        [Description(SourceText)] string source,
        CancellationToken cancellationToken = default)
    {
        var context = await resolver.RequireAsync("pegasus_rundown_get", Scope(source), cancellationToken);
        return await auditor.RecordDenialAsync(
            context,
            "pegasus_rundown_get",
            AuditAggregate,
            null,
            () => AutomationMcpErrors.ExecuteAsync(
                context,
                () => rundowns.GetAsync(context.Actor, source, cancellationToken)),
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_rundown_record",
        Title = "Record a rundown's time",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Records the time your own rundown of one source covered up to, so the next one can start there. fromUtc and coveredToUtc are the window the rundown read; coveredToUtc is at most windowEndUtc from pegasus_rundown_get, and a time later than five minutes before this call is refused. The stored time only moves forward and leaves no gap: when fromUtc is later than the stored time, or coveredToUtc is not later than it, the stored time is left as it is and moved is false. The answer gives coveredToUtc and recordedAtUtc as stored after the call.")]
    public async Task<StaffRundownRecorded> RecordAsync(
        [Description(SourceText)] string source,
        [Description("Where the rundown's window started.")] DateTimeOffset fromUtc,
        [Description("Where the rundown's window ended.")] DateTimeOffset coveredToUtc,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        CancellationToken cancellationToken = default)
    {
        var context = await resolver.RequireAsync("pegasus_rundown_record", Scope(source), cancellationToken);
        var key = AutomationMcpErrors.RequireOperationKey(operationKey);
        return await auditor.RecordDenialAsync(
            context,
            "pegasus_rundown_record",
            AuditAggregate,
            key,
            () => AutomationMcpErrors.ExecuteAsync(
                context,
                () => rundowns.RecordAsync(context.Actor, source, fromUtc, coveredToUtc, cancellationToken)),
            cancellationToken);
    }

    private static string Scope(string source) =>
        StaffRundownPolicy.IsWhatsApp(source) ? AutomationMcp.WhatsAppScope : AutomationMcp.MailScope;
}
