using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>Locks the source message and its standing Case link after the Case workflow lock.</summary>
internal static class EfWhatsAppCaseActionLocks
{
    public static async Task<WhatsAppMessageCaseLinkEntity> LockStandingAsync(
        PegasusDbContext context, Guid caseId, Guid messageId, bool outbound, CancellationToken cancellationToken)
    {
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .FromSqlInterpolated($"SELECT * FROM [RetainedWhatsAppMessages] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {messageId}")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        var link = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .FromSqlInterpolated($"SELECT * FROM [WhatsAppMessageCaseLinks] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {caseId} AND [MessageId] = {messageId} AND [UnlinkedAtUtc] IS NULL")
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        if (message.RevokedAtUtc is not null || (message.FromMe || message.IsCollisionEngineersSender) != outbound)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.ActionNotApplicable);
        }
        return link;
    }
}
