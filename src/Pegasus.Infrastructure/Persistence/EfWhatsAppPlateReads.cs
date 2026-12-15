using Microsoft.EntityFrameworkCore;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The plate reads taken of WhatsApp pictures before their sets were claimed,
/// found by the member token the picture was submitted under (the message's
/// <c>MediaBurstKey</c>). A read counts only for the exact file it was taken
/// from, by SHA-256.
/// </summary>
internal sealed class EfWhatsAppPlateReads(IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppPlateReads
{
    public async Task<WhatsAppStoredPlateRead?> FindAsync(
        string memberToken, string contentHash, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(memberToken) || string.IsNullOrWhiteSpace(contentHash))
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.MediaBurstKey == memberToken
                && message.PreClaimPlateSha256 != null
                && message.PreClaimPlateOutcome != null)
            .Select(message => new
            {
                message.PreClaimPlateBlobKey,
                message.PreClaimPlateSha256,
                message.PreClaimPlateOutcome,
                message.PreClaimPlateRegistration,
                message.PreClaimPlateConfidence,
                message.PreClaimPlateEngineKey,
                message.PreClaimPlateEngineVersion,
                message.PreClaimPlateModelHashes,
                message.PreClaimPlateFailureCode,
                message.PreClaimPlateFailureReason
            })
            .Take(2)
            .ToListAsync(cancellationToken);
        if (rows is not [var row]
            || !string.Equals(row.PreClaimPlateSha256, contentHash, StringComparison.OrdinalIgnoreCase)
            || !Enum.TryParse<VrmRecognitionOutcomeKind>(row.PreClaimPlateOutcome, out var outcome))
        {
            return null;
        }

        return new WhatsAppStoredPlateRead(
            row.PreClaimPlateBlobKey ?? string.Empty,
            row.PreClaimPlateSha256!,
            outcome,
            row.PreClaimPlateRegistration,
            row.PreClaimPlateConfidence,
            row.PreClaimPlateEngineKey ?? string.Empty,
            row.PreClaimPlateEngineVersion ?? string.Empty,
            row.PreClaimPlateModelHashes ?? string.Empty,
            row.PreClaimPlateFailureCode,
            row.PreClaimPlateFailureReason);
    }
}
