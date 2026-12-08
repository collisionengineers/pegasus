using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfWhatsAppReaderComparison(IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppReaderComparison
{
    public async Task<WhatsAppReaderComparison> ReadAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        IReadOnlyList<string> readerIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(readerIds);
        if (fromUtc >= untilUtc || readerIds.Count is < 1 or > 3 || readerIds.Distinct(StringComparer.Ordinal).Count() != readerIds.Count)
        {
            throw new ArgumentException("A comparison needs a time window and one to three distinct reader IDs.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var observations = await context.Set<WhatsAppMessageReaderObservationEntity>().AsNoTracking()
            .Where(item => readerIds.Contains(item.ReaderId) && item.FirstSeenUtc < untilUtc)
            .Select(item => new { item.MessageId, item.ReaderId, item.FirstSeenUtc })
            .ToListAsync(cancellationToken);
        var media = await context.Set<WhatsAppMediaReaderObservationEntity>().AsNoTracking()
            .Where(item => readerIds.Contains(item.ReaderId))
            .GroupBy(item => item.ReaderId)
            .Select(group => new { ReaderId = group.Key, Count = group.Sum(item => item.PutCount), Bytes = group.Sum(item => item.PutBytes) })
            .ToListAsync(cancellationToken);
        var mediaFirstReceipts = await context.Set<WhatsAppMediaReaderObservationEntity>().AsNoTracking()
            .Where(item => readerIds.Contains(item.ReaderId) && item.FirstSeenUtc < untilUtc)
            .GroupBy(item => new { item.Sha256, item.ReaderId })
            .Select(group => new { group.Key.Sha256, group.Key.ReaderId, FirstSeenUtc = group.Min(item => item.FirstSeenUtc) })
            .ToListAsync(cancellationToken);
        var mediaGroups = mediaFirstReceipts.GroupBy(item => item.Sha256, StringComparer.Ordinal)
            .Where(group => group.Min(item => item.FirstSeenUtc) >= fromUtc).ToList();
        var groups = observations.GroupBy(item => item.MessageId)
            .Where(group => group.Min(item => item.FirstSeenUtc) >= fromUtc).ToList();
        var rows = readerIds.Select(readerId =>
        {
            var readerGroups = groups.Where(group => group.Any(item => item.ReaderId == readerId)).ToList();
            var lag = readerGroups.Select(group =>
                (group.Single(item => item.ReaderId == readerId).FirstSeenUtc - group.Min(item => item.FirstSeenUtc)).TotalSeconds).ToList();
            var readerMedia = mediaGroups.Where(group => group.Any(item => item.ReaderId == readerId)).ToList();
            var mediaLag = readerMedia.Select(group =>
                (group.Single(item => item.ReaderId == readerId).FirstSeenUtc - group.Min(item => item.FirstSeenUtc)).TotalSeconds).ToList();
            var files = media.SingleOrDefault(item => item.ReaderId == readerId);
            return new WhatsAppReaderComparisonRow(readerId,
                readerGroups.Count(group => group.Count() == 1),
                readerGroups.Count(group => group.Count() > 1),
                lag.Count == 0 ? null : lag.Average(),
                readerMedia.Count(group => group.Count() == 1),
                readerMedia.Count(group => group.Count() > 1),
                mediaLag.Count == 0 ? null : mediaLag.Average(),
                files?.Count ?? 0, files?.Bytes ?? 0);
        }).ToList();
        return new(fromUtc, untilUtc, rows);
    }
}
