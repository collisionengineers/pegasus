using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Writers that hold both locks take the retained WhatsApp message first,
/// then the Case workflow (or Triage), then the standing link. Queries and
/// chases share this order with merges and guarded links. Check the source
/// and link only after replay, so a later revocation or Unlink cannot undo
/// a committed command's answer.
/// </summary>
internal static class EfWhatsAppCaseActionLocks
{
    internal sealed record Source(Guid Id, bool Revoked, bool Outbound);

    internal static async Task<Source?> LockSourceAsync(
        PegasusDbContext context, Guid? messageId, CancellationToken cancellationToken) =>
        messageId is { } id
            ? await WhatsAppMessageEligibility.Locked(context, [id])
                .Select(message => new Source(
                    message.Id, message.RevokedAtUtc != null, message.FromMe || message.IsCollisionEngineersSender))
                .SingleOrDefaultAsync(cancellationToken)
            : null;

    internal static async Task<WhatsAppMessageCaseLinkEntity> LockStandingAsync(
        PegasusDbContext context, Guid caseId, Source? source, bool outbound, CancellationToken cancellationToken)
    {
        if (source is null)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        }

        var link = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .FromSqlInterpolated($"SELECT * FROM [WhatsAppMessageCaseLinks] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId} AND [MessageId] = {source.Id} AND [UnlinkedAtUtc] IS NULL")
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        if (source.Revoked || source.Outbound != outbound)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.ActionNotApplicable);
        }
        return link;
    }
}
