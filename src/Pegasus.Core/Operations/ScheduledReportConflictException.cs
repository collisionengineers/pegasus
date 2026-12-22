namespace Pegasus.Core.Operations;

public sealed class ScheduledReportConflictException(string message) : InvalidOperationException(message)
{
    public const string Booked = "This report is already scheduled. Cancel the scheduled e-mail first.";
    public const string Sending = "This report is already being sent.";
    public const string Unknown = "Send outcome unknown. Check Sent Items first.";
    public const string Unreadable = "The scheduled e-mail could not be read. Check Scheduled e-mails first.";
}
