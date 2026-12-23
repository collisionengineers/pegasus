using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The pictures Split images took off an e-mail. Each has a receipt of its own
/// on the e-mail's channel, which no message or upload stands behind, so a read
/// or a count of what was received leaves it out. Its reader key marks it: a
/// submitter chooses its own token but never the reader. Its token names the
/// e-mail's receipt it came from, so the e-mail can still find it.
/// </summary>
internal static class SplitEmailPictures
{
    /// <summary>The reader key of such a receipt, which no source reader has.</summary>
    public const string ReaderKey = "email_image_split";

    public const string ReaderVersion = "1";

    private const string TokenPrefix = "email-image-split-";

    /// <summary>The new receipt's own id ends it, so nobody can have submitted the token before.</summary>
    public static string Token(Guid emailReceiptId, Guid receiptId) => $"{TokenPrefix}{emailReceiptId:D}-{receiptId:N}";

    /// <summary>The receipts of what was received, without the split pictures.</summary>
    public static IQueryable<IntakeReceiptEntity> Exclude(IQueryable<IntakeReceiptEntity> receipts) =>
        receipts.Where(receipt => receipt.SourceReaderKey != ReaderKey);

    /// <summary>
    /// One channel's split receipts, sought on (SourceChannel,
    /// ExternalReceiptToken): a count that reads another index leaves them out
    /// without looking up each row's reader key.
    /// </summary>
    public static IQueryable<Guid> ReceiptIds(PegasusDbContext context, string sourceChannel) =>
        context.IntakeReceipts
            .Where(receipt => receipt.SourceChannel == sourceChannel
                && receipt.ExternalReceiptToken.StartsWith(TokenPrefix)
                && receipt.SourceReaderKey == ReaderKey)
            .Select(receipt => receipt.Id);

    /// <summary>The split receipts of the given e-mails, each with the receipt of the e-mail it came from.</summary>
    public static IQueryable<SplitEmailPicture> Of(PegasusDbContext context, Guid[] emailReceiptIds) =>
        from email in context.IntakeReceipts
        where emailReceiptIds.Contains(email.Id)
        from split in context.IntakeReceipts
        where split.SourceChannel == email.SourceChannel
            && EF.Functions.Like(split.ExternalReceiptToken, TokenPrefix + email.Id.ToString() + "-%")
            && split.SourceReaderKey == ReaderKey
        select new SplitEmailPicture { EmailReceiptId = email.Id, ReceiptId = split.Id };
}

internal sealed class SplitEmailPicture
{
    public Guid EmailReceiptId { get; init; }

    public Guid ReceiptId { get; init; }
}
