using Microsoft.EntityFrameworkCore;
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

    /// <summary>
    /// What decides where a set of pictures files without being read: for each
    /// message, the Cases its eligible links name and those of them linked by
    /// staff or Automation (anyone but the system), and the registration each
    /// of those Cases carries now.
    /// </summary>
    internal sealed record Facts(
        Dictionary<Guid, IReadOnlyList<Guid>> Linked,
        Dictionary<Guid, IReadOnlyList<Guid>> Staff,
        Dictionary<Guid, string?> Registrations);

    internal static async Task<Facts> ReadAsync(
        PegasusDbContext db, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        var ids = messageIds.ToArray();
        var rows = await Query(db)
            .AsNoTracking()
            .Where(link => ids.Contains(link.MessageId))
            .Select(link => new { link.MessageId, link.CaseId, link.LinkedByActor })
            .ToListAsync(cancellationToken);
        var linked = rows.GroupBy(row => row.MessageId).ToDictionary(
            group => group.Key, group => (IReadOnlyList<Guid>)[.. group.Select(row => row.CaseId).Distinct()]);
        var staff = rows
            .Where(row => row.LinkedByActor != WhatsAppCaseAssociationPolicy.SystemActorId)
            .GroupBy(row => row.MessageId).ToDictionary(
                group => group.Key, group => (IReadOnlyList<Guid>)[.. group.Select(row => row.CaseId).Distinct()]);
        var caseIds = rows.Select(row => row.CaseId).Distinct().ToArray();
        var registrations = caseIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await db.CaseMatchIndex.AsNoTracking()
                .Where(item => caseIds.Contains(item.CaseId))
                .Select(item => new { item.CaseId, item.NormalizedVrm })
                .ToDictionaryAsync(item => item.CaseId, item => item.NormalizedVrm, cancellationToken);
        return new(linked, staff, registrations);
    }
}
