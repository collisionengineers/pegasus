using System.Security.Cryptography;
using Pegasus.Core.Documents;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.Infrastructure.Custody;

/// <summary>
/// Opens the recovery copy retained for a pending Case document version
/// (<see cref="DocumentVersionEntity.PendingContentStorageKey"/>), verified
/// against the version's recorded hash and length and against what the caller
/// expected (<see cref="ReadLogicalDocumentVersionRequest.PendingCopy"/>).
/// </summary>
internal static class PendingVersionCopy
{
    /// <returns>The verified content, or <c>null</c> when no pending recovery copy is held.</returns>
    public static async Task<LogicalDocumentContent?> OpenAsync(
        IIntakeArtifactStore store,
        DocumentVersionEntity version,
        ReadLogicalDocumentVersionRequest request,
        CancellationToken cancellationToken)
    {
        if (version.ContentLength != request.ExpectedContentLength
            || !CachedDocumentContentStore.FixedHashEquals(version.Sha256, request.ExpectedSha256))
        {
            throw new InvalidDataException("The requested logical content identity does not match durable metadata.");
        }
        if (string.IsNullOrWhiteSpace(version.PendingContentStorageKey)
            || await store.ReadAsync(version.PendingContentStorageKey, cancellationToken) is not { } bytes)
        {
            return null;
        }
        var actual = Convert.ToHexString(SHA256.HashData(bytes.Span));
        if (bytes.Length != version.ContentLength
            || !CachedDocumentContentStore.FixedHashEquals(actual, version.Sha256))
        {
            throw new InvalidDataException("Logical document content verification failed.");
        }
        return new(
            DocumentContentCachePublisherExtensions.StreamOf(bytes),
            version.DocumentId,
            version.Id,
            null,
            version.Sha256,
            version.ContentLength,
            version.FileName,
            version.MediaType);
    }
}
