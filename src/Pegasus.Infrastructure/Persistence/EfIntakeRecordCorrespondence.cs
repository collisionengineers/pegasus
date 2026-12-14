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

        // An Unidentified item can name the message itself even without a receipt.
        // Otherwise the receipt's channel is part of the key, including uploaded .eml.
        var row = await (
            from original in originals
            join source in context.IntakeReceipts on original.ReceiptId equals (Guid?)source.Id into sources
            from receipt in sources.DefaultIfEmpty()
            from message in context.RetainedMailboxMessages
            where (message.FolderScope == inboxFolder || message.FolderScope == uploadFolder)
                && (message.Id == original.MessageId
                    || (original.MessageId == null && receipt != null && message.ExternalReceiptToken == receipt.ExternalReceiptToken
                        && ((receipt.SourceChannel == mailbox && message.FolderScope == inboxFolder)
                            || (receipt.SourceChannel == upload && message.FolderScope == uploadFolder))))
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
