using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Keeps on a message's Case link the Case file its file became. It is set
/// once; the same value again is a no-op and a different one is refused. A
/// chase or a query made from a message is kept on its link by the command
/// that made it, in that command's own transaction (EfWhatsAppCaseActionLocks).
/// </summary>
internal sealed class EfWhatsAppCaseActionLinks(IDbContextFactory<PegasusDbContext> contextFactory)
    : IWhatsAppCaseActionLinks
{
    private const string MessageAggregate = "whatsapp_message";
    private const string PolicyVersion = "whatsapp-case-actions/v1";

    public async Task<WhatsAppLinkedMessage?> ReadAsync(
        Guid caseId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
                from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                join message in context.Set<RetainedWhatsAppMessageEntity>() on link.MessageId equals message.Id
                where link.CaseId == caseId && link.MessageId == messageId && link.UnlinkedAtUtc == null
                select new WhatsAppLinkedMessage(
                    link.Id,
                    message.Id,
                    message.TimestampUtc,
                    message.MessageType,
                    message.StagedBlobKey,
                    message.FileName,
                    message.MimeType,
                    message.RevokedAtUtc != null,
                    link.PromotedCaseDocumentId,
                    link.CaseManualChaseId,
                    link.CaseQueryId,
                    message.FileHash,
                    message.FileSize,
                    message.IsMediaLocallyCachedOnHost,
                    message.FromMe || message.IsCollisionEngineersSender))
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, bool>> ReadLinkStandingAsync(
        Guid caseId, IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var links = await context.Set<WhatsAppMessageCaseLinkEntity>().AsNoTracking()
            .Where(link => link.CaseId == caseId && messageIds.Contains(link.MessageId))
            .Select(link => new { link.MessageId, link.UnlinkedAtUtc }).ToListAsync(cancellationToken);
        return links.GroupBy(link => link.MessageId)
            .ToDictionary(group => group.Key, group => group.Any(link => link.UnlinkedAtUtc == null));
    }

    public Task RecordFiledAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        Guid documentOccurrenceId,
        string operationKey,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        SetOnceAsync(
            actor,
            caseId,
            messageId,
            "whatsapp_media_filed",
            operationKey,
            nowUtc,
            link => link.PromotedCaseDocumentId,
            link => link.PromotedCaseDocumentId == null,
            unset => unset.ExecuteUpdateAsync(
                setters => setters.SetProperty(link => link.PromotedCaseDocumentId, documentOccurrenceId),
                cancellationToken),
            documentOccurrenceId,
            cancellationToken);

    private async Task SetOnceAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        string eventKind,
        string operationKey,
        DateTimeOffset nowUtc,
        System.Linq.Expressions.Expression<Func<WhatsAppMessageCaseLinkEntity, Guid?>> current,
        System.Linq.Expressions.Expression<Func<WhatsAppMessageCaseLinkEntity, bool>> isUnset,
        Func<IQueryable<WhatsAppMessageCaseLinkEntity>, Task<int>> setWhereUnset,
        Guid value,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var linkId = await links
            .AsNoTracking()
            .Where(link => link.CaseId == caseId && link.MessageId == messageId && link.UnlinkedAtUtc == null)
            .Select(link => link.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (linkId == Guid.Empty)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        }

        var changed = await setWhereUnset(
            links.Where(link => link.Id == linkId && link.UnlinkedAtUtc == null).Where(isUnset));
        if (changed == 0)
        {
            // A link ended since it was read is no longer there to record on.
            if (await links.AsNoTracking().AnyAsync(
                    link => link.Id == linkId && link.UnlinkedAtUtc != null,
                    cancellationToken))
            {
                throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
            }

            var kept = await links.AsNoTracking().Where(link => link.Id == linkId).Select(current).SingleAsync(cancellationToken);
            if (kept == value)
            {
                return;
            }

            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
        }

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
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
