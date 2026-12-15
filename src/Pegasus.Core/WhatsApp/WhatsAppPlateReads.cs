using Pegasus.Core.ImageIntake;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// What the plate reader made of one WhatsApp picture before its set was
/// claimed: the terminal outcome the group's scan would record, for the exact
/// staged file (<paramref name="BlobKey"/> and <paramref name="Sha256"/>).
/// The registration is the one the picture offers, already cut to a usable
/// plate and the largest read; it is null for every outcome but a suggestion.
/// </summary>
public sealed record WhatsAppStoredPlateRead(
    string BlobKey,
    string Sha256,
    VrmRecognitionOutcomeKind Outcome,
    string? Registration,
    double? Confidence,
    string EngineKey,
    string EngineVersion,
    string ModelHashes,
    string? FailureCode,
    string? FailureReason);

/// <summary>
/// The reads taken before claim, found again by the member token a picture was
/// submitted under, so the group's scan records the read its roster was cut
/// by instead of reading the picture a second time.
/// </summary>
public interface IWhatsAppPlateReads
{
    /// <summary>
    /// The read stored for the message that member token names, when it was
    /// taken from a file whose SHA-256 is <paramref name="contentHash"/>.
    /// </summary>
    Task<WhatsAppStoredPlateRead?> FindAsync(
        string memberToken, string contentHash, CancellationToken cancellationToken);
}
