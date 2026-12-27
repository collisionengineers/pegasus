using Pegasus.Core.Operations;

namespace Pegasus.Web.Presentation;

public static class ScheduledMailPresentation
{
    public const string SendAt = "Send at";

    public static string Status(ScheduledMailState state) => state switch
    {
        ScheduledMailState.Review => "Review required",
        ScheduledMailState.Unknown => "Send outcome unknown",
        ScheduledMailState.Dispatching => "Sending",
        _ => "Scheduled"
    };

    public static string StatusTone(ScheduledMailState state) => state switch
    {
        ScheduledMailState.Review or ScheduledMailState.Unknown => "amber",
        _ => "blue"
    };

    public static bool NeedsAttention(ScheduledMailState state) =>
        state is ScheduledMailState.Review or ScheduledMailState.Unknown;

    public static string? Reason(string reason) => reason switch
    {
        ScheduledMailReasons.TimePassed => "The scheduled time has passed.",
        ScheduledMailReasons.Unreadable => "The scheduled e-mail could not be read.",
        ScheduledMailReasons.NotSent => "The e-mail was not sent.",
        ScheduledMailReasons.Refused => "The e-mail was refused.",
        ScheduledMailReasons.Closed => "The Case is closed.",
        ScheduledMailReasons.Held => "The Case is on hold.",
        ScheduledMailReasons.Changed => "The Case has changed.",
        ScheduledMailReasons.Recipients => "The recipients' details have changed.",
        ScheduledMailReasons.Rules => "The Principal's report sending rules have changed.",
        ScheduledMailReasons.Report => "The report is no longer ready to send.",
        ScheduledMailReasons.Attachments => "One or more selected attachments changed or are no longer available.",
        ScheduledMailReasons.Staff => "The staff account is no longer available.",
        ScheduledMailReasons.Mailbox => "The mailbox has changed or is no longer available.",
        ScheduledMailReasons.Original => "The original message is no longer available.",
        ScheduledMailReasons.OutcomeUnknown => "The send result is not yet known.",
        _ => null
    };
}
