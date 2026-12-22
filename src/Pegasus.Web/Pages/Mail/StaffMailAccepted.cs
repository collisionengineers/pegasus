using Pegasus.Core.Operations;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Mail;

/// <summary>
/// When a composer's send is done with, for Send chaser, Reply, Reply all,
/// Forward and the rejection e-mail alike (#2982): the dialogue stays closed
/// and the page staff land on says so.
/// </summary>
internal static class StaffMailAccepted
{
    /// <summary>The mailbox took the send (Submitted), or its Sent item is observed (Sent).</summary>
    public static bool Is(StaffMailState? state) => state is StaffMailState.Submitted or StaffMailState.Sent;

    /// <summary>The status line for this outcome, or null. Which outcomes say it is decided here alone.</summary>
    public static string? Sentence(StaffMailState? state) =>
        Is(state) ? OperatorLabels.StaffMail.CorrespondenceSent : null;
}
