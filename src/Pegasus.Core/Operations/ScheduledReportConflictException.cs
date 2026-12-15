namespace Pegasus.Core.Operations;

public sealed class ScheduledReportConflictException(string message) : InvalidOperationException(message)
{
    public const string Booked = "This report is already scheduled. Cancel the scheduled email first.";
    public const string Sending = "This report is already being sent.";
    public const string Unknown = "Send outcome unknown. Check Sent Items first.";
    public const string Unreadable = "The scheduled email could not be read. Check Scheduled emails first.";
}
