using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

internal static class WhatsAppDestinationLinks
{
    // A merge or neighbour alone cannot choose another picture's destination.
    // A sibling signal alongside the message's own evidence still can.
    internal static IQueryable<WhatsAppMessageCaseLinkEntity> Query(PegasusDbContext db) =>
        db.Set<WhatsAppMessageCaseLinkEntity>().Where(link => link.UnlinkedAtUtc == null
            && (link.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId
                || (link.LinkReason != WhatsAppCaseAssociationPolicy.ImageCorrespondenceReason
                    && link.LinkReason != WhatsAppCaseAssociationPolicy.ImageOnCaseReason
                    && link.LinkReason != WhatsAppCaseAssociationPolicy.BurstOrAlbumSiblingReason)));
}
