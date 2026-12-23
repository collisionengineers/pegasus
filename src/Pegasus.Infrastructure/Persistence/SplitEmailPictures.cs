using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The pictures Split images took off an e-mail. Each has a receipt of its own
/// on the e-mail's channel, which no message or upload stands behind: its token
/// names the e-mail's receipt it came from, so a read or a count of what was
/// received leaves it out, and the e-mail can still find it.
/// </summary>
internal static class SplitEmailPictures
{
    /// <summary>The start of such a receipt's token. No sender submits one.</summary>
    private const string TokenPrefix = "email-image-split-";

    public static string Token(Guid emailReceiptId, Guid assetId) => $"{TokenPrefix}{emailReceiptId:D}-{assetId:N}";

    public static bool IsToken(string externalReceiptToken) =>
        externalReceiptToken.StartsWith(TokenPrefix, StringComparison.Ordinal);

    /// <summary>The receipts of what was received, without the split pictures.</summary>
    public static IQueryable<IntakeReceiptEntity> Exclude(IQueryable<IntakeReceiptEntity> receipts) =>
        receipts.Where(receipt => !receipt.ExternalReceiptToken.StartsWith(TokenPrefix));

    /// <summary>
    /// One channel's split receipts, sought on (SourceChannel,
    /// ExternalReceiptToken): a count that reads another index leaves them out
    /// without looking up each row's token.
    /// </summary>
    public static IQueryable<Guid> ReceiptIds(PegasusDbContext context, string sourceChannel) =>
        context.IntakeReceipts
            .Where(receipt => receipt.SourceChannel == sourceChannel
                && receipt.ExternalReceiptToken.StartsWith(TokenPrefix))
            .Select(receipt => receipt.Id);

    /// <summary>The split receipts of the given e-mails, each with the receipt of the e-mail it came from.</summary>
    public static IQueryable<SplitEmailPicture> Of(PegasusDbContext context, Guid[] emailReceiptIds) =>
        from email in context.IntakeReceipts
        where emailReceiptIds.Contains(email.Id)
        from split in context.IntakeReceipts
        where split.SourceChannel == email.SourceChannel
            && EF.Functions.Like(split.ExternalReceiptToken, TokenPrefix + email.Id.ToString() + "-%")
        select new SplitEmailPicture { EmailReceiptId = email.Id, ReceiptId = split.Id };
}

internal sealed class SplitEmailPicture
{
    public Guid EmailReceiptId { get; init; }

    public Guid ReceiptId { get; init; }
}
