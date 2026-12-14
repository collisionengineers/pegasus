using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfIntakeRecordCorrespondence(IDbContextFactory<PegasusDbContext> contextFactory)
    : IIntakeRecordCorrespondence
{
    public async Task<IntakeRecordChat?> ReadChatAsync(
        IntakeRecord record, WhatsAppPage page, CancellationToken cancellationToken)
    {
        // Never take the chat, message ids or interval from the address.
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        IReadOnlyList<Guid> receipts;
        Guid? mergedInto = null;
        if (record.ImageIntakeId is { } id)
        {
            var image = await context.ImageIntakes.Where(row => row.Id == id)
                .Select(row => new { row.OriginReceiptId, row.SubmissionGroupId, row.MergedIntoCaseId })
                .SingleOrDefaultAsync(cancellationToken);
            if (image is null)
            {
                return null;
            }
            receipts = await EfImageIntakeStore.ResolveOrderedImageReceiptIdsAsync(
                context, image.OriginReceiptId, image.SubmissionGroupId, cancellationToken);
            mergedInto = image.MergedIntoCaseId;
        }
        else
        {
            var item = await context.UnidentifiedItems.Where(row => row.Id == record.UnidentifiedItemId)
                .Select(row => new { row.OriginKind, row.OriginId })
                .SingleOrDefaultAsync(cancellationToken);
            if (item is null)
            {
                return null;
            }
            receipts = item.OriginKind == nameof(UnidentifiedOriginKind.Receipt)
                ? [item.OriginId]
                : (await EfImageIntakeStore.ResolveGroupMemberReceiptsAsync(context, item.OriginId, cancellationToken))
                    .Select(member => member.ProcessedReceiptId).ToArray();
        }
        var tokens = await EfImageSourceResolution.MemberTokensAsync(context, receipts, cancellationToken);
        var window = await EfImageSourceResolution.WindowAsync(context, tokens, cancellationToken);
        return window is null
            ? null
            : new(await EfWhatsAppReads.PageAsync(context, window.Messages(context), page, cancellationToken), mergedInto);
    }

    public async Task<CaseCorrespondenceEmail?> ReadMailAsync(
        IntakeRecord record,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var originals = record.ImageIntakeId is { } imageId
            ? context.ImageIntakes.Where(image => image.Id == imageId)
                .Select(image => new { ReceiptId = (Guid?)image.OriginReceiptId, MessageId = (Guid?)null })
            : context.UnidentifiedItems.Where(item => item.Id == record.UnidentifiedItemId)
                .Select(item => new
                {
                    ReceiptId = item.OriginKind == nameof(UnidentifiedOriginKind.Receipt) ? (Guid?)item.OriginId : null,
                    MessageId = item.SourceMessageId
                });
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        var upload = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.ManualUpload);
        var inboxFolder = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Inbox);
        var uploadFolder = EfRetainedMailboxMessageStore.ToCode(MailFolderScope.Upload);

        // A known id (even without a receipt) and a receipt token are
        // disjoint routes. Keep each lookup on its index. An ambiguous
        // token fails the read, as in the retained mailbox store.
        var byId = originals.Where(original => original.MessageId.HasValue)
            .Select(original => new { original.ReceiptId, original.MessageId });
        var byToken =
            from original in originals
            where original.MessageId == null
            join receipt in context.IntakeReceipts on original.ReceiptId equals (Guid?)receipt.Id
            where (receipt.SourceChannel == mailbox || receipt.SourceChannel == upload)
                && receipt.ExternalReceiptToken != ""
            join message in context.RetainedMailboxMessages
                on receipt.ExternalReceiptToken equals message.ExternalReceiptToken
            where message.FolderScope == (receipt.SourceChannel == mailbox ? inboxFolder : uploadFolder)
            select new { original.ReceiptId, MessageId = (Guid?)message.Id };

        var row = await (
            from match in byId.Concat(byToken)
            join message in context.RetainedMailboxMessages on match.MessageId equals (Guid?)message.Id
            where message.FolderScope == inboxFolder || message.FolderScope == uploadFolder
            join source in context.IntakeReceipts on match.ReceiptId equals (Guid?)source.Id into sources
            from receipt in sources.DefaultIfEmpty()
            select new
            {
                message.Id,
                message.ReceivedAtUtc,
                message.SenderDisplayName,
                message.SenderAddress,
                message.Subject,
                Classification = receipt == null ? null : receipt.MailClassificationDecision,
                EffectiveSender = receipt == null || receipt.MailRouteDecision == null
                    ? null : receipt.MailRouteDecision.EffectiveSenderAddress
            }).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : new CaseCorrespondenceEmail(
            row.Id, row.ReceivedAtUtc, row.EffectiveSender, row.SenderDisplayName, row.SenderAddress, row.Subject,
            row.Classification is null ? null : EfIntakeReceiptStore.MapMailClassificationDecision(row.Classification).Category);
    }
}
