using System.Security.Cryptography;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// Opens the copy intake retained of an intake asset, verified against the
/// asset's recorded hash and length and against what the caller expected. It
/// is the read the offline reader serves every intake asset with, and the one
/// production serves a system read of a file whose Box custody is not yet
/// confirmed with (<see cref="ReadLogicalDocumentVersionRequest.BeforeCustody"/>).
/// </summary>
internal static class RetainedIntakeCopy
{
    /// <returns>The verified content, or <c>null</c> when no retained copy is held.</returns>
    public static async Task<LogicalDocumentContent?> OpenAsync(
        IIntakeArtifactStore store,
        IntakeAssetEntity asset,
        ReadLogicalDocumentVersionRequest request,
        CancellationToken cancellationToken)
    {
        if (asset.ContentLength != request.ExpectedContentLength
            || !CachedDocumentContentStore.FixedHashEquals(asset.ContentHash, request.ExpectedSha256))
        {
            throw new InvalidDataException("The requested logical content identity does not match durable metadata.");
        }
        if (await store.ReadAsync(asset.StorageKey, cancellationToken) is not { } bytes)
        {
            return null;
        }
        var actual = Convert.ToHexString(SHA256.HashData(bytes.Span));
        if (bytes.Length != asset.ContentLength
            || !CachedDocumentContentStore.FixedHashEquals(actual, asset.ContentHash))
        {
            throw new InvalidDataException("Logical document content verification failed.");
        }
        return new(
            DocumentContentCachePublisherExtensions.StreamOf(bytes),
            null,
            null,
            asset.Id,
            asset.ContentHash,
            asset.ContentLength,
            asset.FileName,
            asset.MediaType);
    }
}
