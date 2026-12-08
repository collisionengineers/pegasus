namespace Pegasus.Core.WhatsApp;

/// <summary>Each reader's contribution among items first observed by the selected readers in the requested interval.</summary>
public sealed record WhatsAppReaderComparisonRow(
    string ReaderId,
    int OnlyReaderMessages,
    int SharedMessages,
    double? MeanFirstReceiptLagSeconds,
    int OnlyReaderMedia,
    int SharedMedia,
    double? MeanMediaFirstReceiptLagSeconds,
    long RetainedMediaPutCount,
    long RetainedMediaPutBytes);

public sealed record WhatsAppReaderComparison(
    DateTimeOffset FromUtc,
    DateTimeOffset UntilUtc,
    IReadOnlyList<WhatsAppReaderComparisonRow> Readers);

/// <summary>Reads observations for a common window. Historical messages with no observation are unknown.</summary>
public interface IWhatsAppReaderComparison
{
    Task<WhatsAppReaderComparison> ReadAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset untilUtc,
        IReadOnlyList<string> readerIds,
        CancellationToken cancellationToken);
}
