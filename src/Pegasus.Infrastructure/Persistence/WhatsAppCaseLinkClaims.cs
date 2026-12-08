using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Keeps on a message's standing Case link what a Case command made from the
/// message — a chase, or a query — inside that command's own transaction, so
/// the record and the link commit or roll back together. The link row is read
/// under <c>UPDLOCK, HOLDLOCK</c>: an unlink of the same link waits until the
/// command ends, and a link that ended before the command is read as gone.
/// </summary>
internal static class WhatsAppCaseLinkClaims
{
    private const string MessageAggregate = "whatsapp_message";
    private const string PolicyVersion = "whatsapp-case-actions/v1";

    /// <summary>
    /// Sets <paramref name="value"/> on the standing link of
    /// <paramref name="messageId"/> to <paramref name="caseId"/> through
    /// <paramref name="set"/>, with one history row, or refuses: the link is
    /// gone or ended (<see cref="WhatsAppCaseLinkError.LinkNotFound"/>), or
    /// it already keeps another record (<see cref="WhatsAppCaseLinkError.AlreadyRecorded"/>).
    /// The same value again changes nothing. The caller saves and commits.
    /// </summary>
    internal static async Task ClaimAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid messageId,
        Func<WhatsAppMessageCaseLinkEntity, Guid?> current,
        Action<WhatsAppMessageCaseLinkEntity, Guid> set,
        Guid value,
        string eventKind,
        ActionActor actor,
        string operationKey,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(set);
        var link = await EfWhatsAppCaseActionLocks.LockStandingAsync(
            context, caseId, messageId, outbound: true, cancellationToken);

        var kept = current(link);
        if (kept == value)
        {
            return;
        }

        if (kept is not null)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
        }

        set(link, value);
        EfOrganizationAdministration.AddHistory(
            context,
            MessageAggregate,
            messageId,
            eventKind,
            actor,
            operationKey,
            nowUtc,
            null,
            new { CaseId = caseId },
            new { CaseId = caseId, Recorded = value },
            PolicyVersion);
    }
}
