using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.WhatsApp;

/// <summary>
/// The reader's files in the <c>transient-intake</c> container under
/// <c>whatsapp-staging/</c>, where the Web and the Worker identities are Blob
/// Data Owner. A file is written once, named by its content, so a second
/// upload of the same content leaves the first as it is.
/// </summary>
public sealed class AzureBlobWhatsAppMediaStaging(
    BlobContainerClient container,
    bool allowCreateIfNotExists = false) : IWhatsAppMediaStaging
{
    public async Task<string> StoreAsync(
        string sha256,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken)
    {
        var key = KeyOf(sha256);
        if (allowCreateIfNotExists)
        {
            await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        }

        try
        {
            await container.GetBlobClient(key).UploadAsync(
                BinaryData.FromBytes(content),
                new BlobUploadOptions
                {
                    HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
                },
                cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is 409 or 412)
        {
            // The same content is already kept under this name.
        }

        return key;
    }

    public async Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
    {
        EnsureKey(storageKey);
        try
        {
            var download = await container.GetBlobClient(storageKey).DownloadContentAsync(cancellationToken);
            return download.Value.Content.ToMemory();
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken)
    {
        EnsureKey(storageKey);
        return (await container.GetBlobClient(storageKey).ExistsAsync(cancellationToken)).Value;
    }

    public async Task<long?> LengthAsync(string storageKey, CancellationToken cancellationToken)
    {
        EnsureKey(storageKey);
        try
        {
            return (await container.GetBlobClient(storageKey).GetPropertiesAsync(cancellationToken: cancellationToken))
                .Value.ContentLength;
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string storageKey, CancellationToken cancellationToken)
    {
        EnsureKey(storageKey);
        await container.GetBlobClient(storageKey).DeleteIfExistsAsync(
            DeleteSnapshotsOption.IncludeSnapshots,
            cancellationToken: cancellationToken);
    }

    internal static string KeyOf(string sha256)
    {
        var key = WhatsAppMediaKeys.KeyOf(sha256);
        EnsureKey(key);
        return key;
    }

    internal static void EnsureKey(string key)
    {
        if (!WhatsAppMediaKeys.IsKey(key))
        {
            throw new ArgumentException("The staged WhatsApp file name is not valid.", nameof(key));
        }
    }
}

/// <summary>
/// The reader's files on the local artifact root, for DevelopmentOffline and
/// the integration tests: the same names as files, each written once.
/// </summary>
public sealed class FileSystemWhatsAppMediaStaging(string rootPath) : IWhatsAppMediaStaging
{
    public async Task<string> StoreAsync(
        string sha256,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken)
    {
        var key = AzureBlobWhatsAppMediaStaging.KeyOf(sha256);
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous))
            {
                await stream.WriteAsync(content, cancellationToken);
            }

            try
            {
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // A competing publication is usable only when the final file is complete.
                var existing = await File.ReadAllBytesAsync(path, cancellationToken);
                var existingHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(existing));
                if (!string.Equals(existingHash, sha256, StringComparison.Ordinal))
                {
                    var suppliedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.Span));
                    if (!string.Equals(suppliedHash, sha256, StringComparison.Ordinal))
                    {
                        throw;
                    }

                    // Replace only a corrupt final file and only with verified bytes.
                    File.Move(temporaryPath, path, overwrite: true);
                }
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        return key;
    }

    public async Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken)
    {
        AzureBlobWhatsAppMediaStaging.EnsureKey(storageKey);
        var path = PathOf(storageKey);
        if (!File.Exists(path))
        {
            return null;
        }

        return await File.ReadAllBytesAsync(path, cancellationToken);
    }

    public Task<long?> LengthAsync(string storageKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AzureBlobWhatsAppMediaStaging.EnsureKey(storageKey);
        var file = new FileInfo(PathOf(storageKey));
        return Task.FromResult(file.Exists ? file.Length : (long?)null);
    }

    public Task<bool> ExistsAsync(string storageKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AzureBlobWhatsAppMediaStaging.EnsureKey(storageKey);
        try
        {
            var attributes = File.GetAttributes(PathOf(storageKey));
            if ((attributes & FileAttributes.Directory) != 0)
            {
                throw new IOException("The WhatsApp media key names a directory, not a staged file.");
            }

            return Task.FromResult(true);
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult(false);
        }
        catch (DirectoryNotFoundException)
        {
            return Task.FromResult(false);
        }
    }

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken)
    {
        AzureBlobWhatsAppMediaStaging.EnsureKey(storageKey);
        try
        {
            File.Delete(PathOf(storageKey));
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was ever kept here.
        }

        return Task.CompletedTask;
    }

    private string PathOf(string key) => Path.Combine(rootPath, key.Replace('/', Path.DirectorySeparatorChar));
}
