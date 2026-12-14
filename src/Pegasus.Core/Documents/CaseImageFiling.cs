namespace Pegasus.Core.Documents;

/// <summary>One arrival, identified independently of the bytes it carries.</summary>
public sealed record CaseImageCandidate(
    string OperationKey,
    DocumentSemanticRole SemanticRole,
    string MediaType,
    string Sha256,
    Guid? IntakeAssetId = null,
    Guid? StagedReceiptId = null);

/// <summary>
/// Only the first arrival of each set of identical bytes can claim them on
/// the Case. Each later arrival still needs its own decision for replay and
/// for a staff override on Upload.
/// </summary>
public sealed record CaseImageFiling(
    string OperationKey,
    string Sha256,
    Guid? IntakeAssetId,
    Guid? StagedReceiptId,
    int Ordinal)
{
    public const string DuplicateEvent = "case_image_already_held";
    public const int MaximumOperationKeyLength = 256;

    public static bool IsCaseImage(DocumentSemanticRole role) => role == DocumentSemanticRole.Image;

    /// <summary>
    /// A declared upload can first reserve by staged receipt alone. Its
    /// verified asset becomes known after processing. Replaying the roster
    /// must still match that staged receipt and the original bytes.
    /// </summary>
    public bool Matches(string storedHash, Guid? storedAssetId, Guid? storedStagedReceiptId) =>
        string.Equals(Sha256, storedHash, StringComparison.Ordinal)
        && StagedReceiptId == storedStagedReceiptId
        && (IntakeAssetId == storedAssetId
            || (StagedReceiptId.HasValue && (!storedAssetId.HasValue || !IntakeAssetId.HasValue)));

    /// <summary>
    /// Preserve the caller's filing order. A compressed copy and a full-size
    /// original have different stored bytes and can both claim their hashes.
    /// </summary>
    public static IReadOnlyList<CaseImageFiling> Prepare(IEnumerable<CaseImageCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var operations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var images = new List<CaseImageFiling>();
        foreach (var candidate in candidates)
        {
            if (!IsCaseImage(candidate.SemanticRole))
            {
                continue;
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(candidate.OperationKey, nameof(candidates));
            var key = candidate.OperationKey.Trim();
            if (key.Length > MaximumOperationKeyLength
                || !operations.Add(key))
            {
                throw new ArgumentException("Each image needs a distinct custody operation key within the storage limit.", nameof(candidates));
            }
            if (candidate.Sha256 is not { Length: 64 } || !candidate.Sha256.All(char.IsAsciiHexDigit))
            {
                throw new ArgumentException("The Case image needs the SHA-256 of its stored bytes.", nameof(candidates));
            }

            var hash = candidate.Sha256.ToLowerInvariant();
            images.Add(new(key, hash, candidate.IntakeAssetId, candidate.StagedReceiptId, images.Count));
        }
        return images;
    }
}
